# SPDX-License-Identifier: MIT
"""What an agent needs to know about the oml connector, for `oml code prompt`, the `execute` tool of
`oml code serve` and `oml code instructions`. Written for small models: short lines, one way to do each thing,
a worked example. The runtime's own text (codemode_runtime/) stays as it is; this is added after it."""

import json
import os

# The output shapes of the main reads, shared with `oml code --help` (src/CodeMode.cs reads the same file).
with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "oml_reads.txt"), encoding="utf-8") as _f:
    _READS = _f.read().rstrip("\n")

# Used when the server cannot be asked for its own descriptions.
_FALLBACK = [
    ("read", "commands that only read: inspect, describe, find, query, tree, flow, stats, header, export, check, review, "
             "architecture --publish-order, map, doc, spec, explain-warning, memory recall/list/why/inspect/consolidate/usage/retention, batch, help and a command's --help."),
    ("write", "commands that change files: new, apply (to a staged copy), migrate, spec check, memory add/retract/revise/link/confirm/archive/restore; "
              "architecture, app extract/pack, openapi, test bdd, test scenarios, test data module (they write a file by default); "
              "a read command with a file output (--out, --html, --md, --notes, --save, --prepare, --assets, --init-rules, --force, check --json <file>)."),
    ("gated", "install, publish, references, pull, apply --user-approved, studio open."),
]

_POLICY = {"allow": "runs at once", "ask": "pauses until the user approves", "deny": "denied"}
_DEFAULT_POLICY = {"read": "allow", "write": "allow", "gated": "ask"}

_BODY = """\
Each takes one argument, args: the oml command line as a list of strings, without "oml". It returns
{"exit": 0, "output": ..., "stderr": "..."}, also when exit is not 0; output is oml's JSON, sometimes still as text.
These forms of the tool work (nothing else; never tools.oml.read("inspect", ...) or tools.oml.read(["inspect", ...])):
  r = tools.oml.read(args=["inspect", "Orders.oml", "--own"])
  r = call("oml.read", {"args": ["inspect", "Orders.oml", "--own"]})
  rs = parallel([("oml.read", {"args": ["describe", "A.oml", "GetOrders"]}), ("oml.read", {"args": ["find", "Order*", "A.oml"]})])
parallel() takes pairs of ("oml.<tool>", {"args": [...]}), never lambdas or calls.

The easy way, helpers.oml (parses output, raises ToolError when the command failed):
  oml = helpers.oml
  info = oml.read("inspect", "Orders.oml", "--only", "entities")   # or oml.read(["inspect", "Orders.oml", ...]): one list works too
  a, b = oml.many([("read", ["check", "A.oml"]), ("read", ["check", "B.oml"])])   # parallel
  u, d = oml.many([["map", "uses", "GetOrders"], ["describe", "A.oml", "GetOrders"]])   # the tool may be left out
  outs = [oml.J(r["output"]) for r in rs]   # J parses JSON text, returns anything else as it is

{READS}

Rules:
- Paths are relative to the project folder; use forward slashes.
- The server keeps a module open after the first read, so reading it again is cheap.
- One program for the whole step: read, filter, decide, write. Independent calls go in one many() or parallel().
- The result is the last expression, or `return value` at the top level.
- Return only what you need: counts, names, the few fields you will use. Never return whole inspect, export or check output.
  Large values may stay inside the program (a whole inspect is fine there); only the result costs you.
  pick(rows, ["name", "kind"]) keeps those keys of a dict or of each dict in a list; table(rows, cols=["name", "kind"])
  returns {"cols": [...], "rows": [[...], ...]}, each key once instead of on every row.
- Look several tools up in one call: describe(["oml.read", "oml.gated"], compact=False) (the whole description and schema of each, a dict by name). The default list form is compact: every parameter with its enum values and description, without the raw schema.
- search() is limited by default: 10 matches for a query, 50 for none. It says so (stderr, or a note in the logs); pass limit=N for more.
  describe("ns") and catalog() list every tool; catalog("oml") gives dicts (path, params, required, policy, description) to filter in Python.
  A failed program's variables come back as shapes with the command that reads each whole (code get --select variables.NAME).
- When .oml/codemode.json has "compact_results": true (off by default; a person sets it), a result list of dicts with the same
  keys comes back as {"$cols": [keys], "$rows": [[values], ...]}: the same data, each key once, marked resultCompact.
- A gated call pauses the program: tell the user what is pending and the approve command from the hint. Several
  independent gated calls in one many() or parallel() pause once and are approved together."""


def prompt(tools):
    """The oml section of the `execute` tool description. ``tools``: [(name, description, policy)] from the server
    and the policy; empty when the server cannot be asked."""
    fallback = dict(_FALLBACK)
    lines = ["The oml namespace runs the oml command line (OutSystems 11 modules). Its tools:"]
    for name, text, action in tools or [(n, t, _DEFAULT_POLICY.get(n)) for n, t in _FALLBACK]:
        summary = " ".join(str(text or fallback.get(name, "")).split())
        policy = _POLICY.get(action or "")
        lines.append("- oml.%s: %s%s" % (name, summary, (" (%s)" % policy) if policy else ""))
    return "\n".join(lines) + "\n" + _BODY.replace("{READS}", _READS)


_SECTION = """\
### The oml connector

{prompt}

Use `oml code run` instead of single `oml` calls when a step needs three or more oml commands, or when you would
read a large output only to pick a few fields from it. One call, or one `oml batch` that returns little: run oml
directly.

Example, `.oml/code/entities.py`:

```python
oml = helpers.oml
files = ["modules/Orders.oml", "modules/Customers.oml"]
infos = oml.many([("read", ["inspect", f, "--only", "entities", "--own"]) for f in files])
{{f: [e["name"] for e in info.get("entities", [])] for f, info in zip(files, infos)}}
```
"""


def instructions(block):
    """The runtime's instructions block (its folders come from the config oml writes) with the oml section added."""
    return block.rstrip("\n") + "\n\n" + _SECTION.format(prompt=prompt([])).rstrip("\n") + "\n"


def drop_key(path, key):
    """Take one top-level key out of the config file init wrote."""
    with open(path, encoding="utf-8") as handle:
        raw = json.load(handle)
    if raw.pop(key, None) is not None:
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(json.dumps(raw, indent=2, ensure_ascii=True) + "\n")


def drop_own_connector(path, report):
    """`oml code init` read the project's MCP server list. oml adds its own `oml` connector and rules, so a server
    called oml in that list is left out of `.oml/codemode.json`, with the rules init wrote for it."""
    with open(path, encoding="utf-8") as handle:
        raw = json.load(handle)
    if "oml" not in raw.get("connectors", {}):
        return
    del raw["connectors"]["oml"]
    policy = raw.get("policy") or {}
    for key in ("allow", "ask", "deny"):
        if isinstance(policy.get(key), list):
            policy[key] = [r for r in policy[key] if not _for_oml(r)]
            if isinstance(report.get("policy", {}).get(key), list):
                report["policy"][key] = [r for r in report["policy"][key] if not _for_oml(r)]
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(json.dumps(raw, indent=2, ensure_ascii=True) + "\n")
    report.get("connectors", {}).pop("oml", None)
    report.setdefault("notes", []).append("The server list names an oml MCP server; it is left out: oml code adds its own oml connector.")


def _for_oml(rule):
    tool = rule.get("tool") if isinstance(rule, dict) else rule
    return isinstance(tool, str) and tool.startswith("oml.")
