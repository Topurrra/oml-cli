# SPDX-License-Identifier: MIT
"""What a run uses only on demand: the half of the Python guest runner that sandbox_runner.py reads on first use.

sandbox_runner.py is the guest's __main__ script, so CPython compiles all of it on every start (there is no .pyc for a
script). Everything a plain program never touches lives here instead, and sandbox_runner.py reads and compiles this file
(it sits in the same folder) the first time a program, or the warm pool's preload, needs one of these:
  - shape, pick, table, compact, summarize, diff, describe_many, catalog, snippet (compiled again from the source
    strings below, each on its first call);
  - repeat, grep, head, tail;
  - the run context: typed --arg text, the repr, notes, failure variables, the session and the prepared namespace;
  - the helper modules a warm guest preloads.

The runner puts these names in this module's namespace before it runs: ToolError, _jsonable, _HOLD, _NOTES, _LAZY_NAMES and
_PY_KEYWORDS. Keep both files together; a missing copy of this one is an error that names it, only when one of the
above is used.
"""

import ast
import io
import json
import re
import sys
import types


class _Listing(list):
    """A list of lines that carries .total and .more (see grep)."""

    total = 0
    more = 0


def _lazy_module(name, source, **names):
    module = types.ModuleType(name)
    module.__dict__.update(names)
    exec(compile(source, "<%s>" % name, "exec"), module.__dict__)
    return module


# -- repeat, grep, head, tail ---------------------------------------------------------------------------------------------

_TOOLS = {}


def _build_tools():
    call_batch = _HOLD["call_batch"]

    def _run_failed(value, ok):
        # Why one run of repeat() counts as failed, or None.
        if isinstance(value, ToolError):
            return {"error": value.kind, "message": value.message}
        if ok is not None:
            try:
                if ok(value):
                    return None
            except Exception as exc:
                return {"result": value, "check_raised": "%s: %s" % (type(exc).__name__, exc)}
            return {"result": value}
        if isinstance(value, dict) and value.get("ok") is False:
            return {"result": value}
        return None

    def repeat(path, args=None, n=5, ok=None, until_fail=False, concurrency=1, keep=5):
        # Runs one tool call n times and returns only what failed. A run fails when the call raises ToolError, when
        # ok(result) is false, or, with no ok, when the result is a dict whose "ok" is false. until_fail=True stops at the
        # first failure; concurrency runs that many at a time. Built on parallel(), so every call is gated and logged.
        n = int(n)
        concurrency = max(1, int(concurrency))
        if n < 1:
            raise ValueError("repeat(): n must be at least 1")
        runs = 0
        failures = []
        failed = 0
        while runs < n and not (until_fail and failed):
            size = min(concurrency, n - runs)
            for value in call_batch([(path, dict(args or {}))] * size, return_errors=True):
                runs += 1
                why = _run_failed(value, ok)
                if why is not None:
                    failed += 1
                    if len(failures) < keep:
                        failures.append(dict(why, run=runs))
        return {
            "runs": runs,
            "passed": runs - failed,
            "failed": failed,
            "failures": failures,
            "failures_omitted": failed - len(failures),
            "stopped_early": runs < n,
        }

    def _rows(text):
        if text is None:
            return []
        if isinstance(text, (list, tuple)):
            return [str(row) for row in text]
        return str(text).splitlines()

    def grep(text, pattern, context=0, limit=50, ignore_case=False, invert=False):
        # The lines of text (a string or a list of lines) that match a regular expression; context adds lines around
        # each match. The result is a list with .total (all matching lines) and .more (matches beyond limit, not shown).
        rows = _rows(text)
        matcher = re.compile(pattern, re.IGNORECASE if ignore_case else 0)
        matches = [i for i, row in enumerate(rows) if bool(matcher.search(row)) != bool(invert)]
        shown = matches[: max(0, int(limit))]
        picked = []
        last = -1
        for i in shown:
            for j in range(max(last + 1, i - int(context)), min(len(rows), i + int(context) + 1)):
                picked.append(rows[j])
                last = j
        out = _Listing(picked)
        out.total = len(matches)
        out.more = len(matches) - len(shown)
        return out

    def tail(text, n=20):
        rows = _rows(text)
        return "\n".join(rows[-int(n):] if int(n) > 0 else [])

    def head(text, n=20):
        return "\n".join(_rows(text)[: max(0, int(n))])

    return {"repeat": repeat, "grep": grep, "head": head, "tail": tail}


def params(channel, path):
    # Not cached: a warm guest outlives a run.
    return channel.request({"op": "describe", "target": path}).get("result", {}).get("params", []) or []


def positional(channel, path, pos):
    # Positional arguments of a tool call follow the stub: required first, then optional.
    names = params(channel, path)
    if len(pos) > len(names):
        raise TypeError("%s takes at most %d positional arguments (%d given)" % (path, len(names), len(pos)))
    return dict(zip(names, pos))


def sanitize(name):
    # The name a tool is reachable under when it is not a Python identifier. Must agree with StubGenerator.SanitizeName on the host.
    out = []
    for ch in name:
        ok = ("a" <= ch <= "z") or ("A" <= ch <= "Z") or ("0" <= ch <= "9") or ch == "_"
        out.append(ch if ok else "_")
    text = "".join(out)
    if not text:
        return "_"
    if "0" <= text[0] <= "9":
        text = "_" + text
    return text + "_" if text in _PY_KEYWORDS else text


def search_tools(query="", namespace=None, limit=20, detail="summary"):
    # Progressive disclosure: "names" -> ["ns.tool", ...]; "summary" -> path, typed signature,
    # one-line description, policy; "full" -> also the whole description, JSON Schema and Python stub.
    mode = str(detail).strip().lower().replace("-", "_").replace(" ", "_")
    if mode == "schema" or mode == "full_schema":
        mode = "full"
    if mode not in ("names", "summary", "full"):
        raise ValueError("detail must be 'names', 'summary' or 'full', not %r" % (detail,))
    hits = _HOLD["search"](query, namespace, limit)
    if mode == "names":
        return [h.get("path", "") for h in hits]
    out = []
    for h in hits:
        d = _HOLD["describe"](h.get("path", ""))
        item = {
            "path": d.get("path"),
            "signature": d.get("typed", d.get("signature")),
            "description": d.get("summary", "") if mode == "summary" else d.get("description", ""),
            "policy": d.get("policy"),
        }
        if mode == "full":
            item["schema"] = d.get("schema")
            item["stub"] = d.get("stub")
            item["fields"] = d.get("fields") or []
        out.append(item)
    return out


def skills(query=""):
    # Saved skills as [{"name", "description"}], optionally filtered by a case-insensitive substring.
    listing = _HOLD["chan"].request({"op": "call", "tool": "$skills.list", "args": {}}).get("result") or []
    needle = str(query).strip().lower()
    if needle:
        listing = [s for s in listing
                   if needle in s.get("name", "").lower() or needle in s.get("description", "").lower()]
    return listing


def use_skill(name):
    # The host reads <home>/skills/<name>/skill.py (logged with its SHA-256); it runs here in a fresh
    # namespace with the same guest API. The result is a module: m = use_skill("x"); m.run(...).
    info = _HOLD["chan"].request({"op": "call", "tool": "$skills.load", "args": {"name": str(name)}}).get("result") or {}
    skill_name = info.get("name", str(name))
    module = types.ModuleType(skill_name)
    module.__dict__.update(_HOLD["make_env"]())
    module.__dict__["__name__"] = skill_name
    exec(compile(info.get("source", ""), "<skill:%s>" % skill_name, "exec"), module.__dict__)
    return module


def tool(name):
    if name in ("search_tools", "skills", "use_skill"):
        return globals()[name]
    if not _TOOLS:
        _TOOLS.update(_build_tools())
    return _TOOLS[name]


# -- helper modules compiled and run ahead of the run frame (the warm pool's preload) --------------------------------------

class _PreloadUnavailable(BaseException):
    """Raised by the stand-ins a helper sees while it is preloaded: the guest API is not there yet. A BaseException, so a
    helper's own `except Exception` cannot swallow it and keep a half-built module."""


_PRELOAD_API = (
    "call", "call_batch", "parallel", "search", "search_tools", "describe", "skills", "use_skill", "step",
    "repeat", "grep", "head", "tail",
)


class Preloaded(object):
    """Helper modules compiled and run ahead of the run frame (op "preload"), so the run does not pay for them.

    Each helper runs once, in a namespace where the guest API is a stand-in that raises when called. A helper whose top
    level only defines things (functions, classes, constants, imports) loads; one that calls the API, reads args,
    state or a connector namespace, prints, or raises is dropped, and the run loads it from its run frame as usual.
    When the run frame names a helper with the same name and sha256, the module is reused and the real API replaces
    the stand-ins in its namespace (names the helper bound itself stay). Nothing leaks between runs: a guest process
    runs one program and then exits, so a preloaded module is used by one run only."""

    def __init__(self):
        self._mods = {}  # name -> (sha256, module, {name: stand-in})
        self._real = {}  # the guest API of the run, once a helper is attached

    def load(self, specs):
        stand_ins = {}
        for name in _PRELOAD_API + tuple(_LAZY_NAMES):
            stand_ins[name] = self._stand_in(name)
        ns = types.SimpleNamespace()  # lets a later helper use an earlier one while it loads
        for spec in specs:
            name = str(spec.get("name", ""))
            module = types.ModuleType("helpers." + name)
            module.__dict__.update(stand_ins)
            module.__dict__.update({"__builtins__": __builtins__, "ToolError": ToolError, "helpers": ns})
            module.__dict__["__name__"] = "helpers." + name
            out = io.StringIO()
            real = sys.stdout, sys.stderr
            sys.stdout = sys.stderr = out
            try:
                exec(compile(spec.get("source", ""), "<helper:%s>" % name, "exec"), module.__dict__)
                ok = not out.getvalue()
            except BaseException:
                ok = False
            finally:
                sys.stdout, sys.stderr = real
            if not ok:
                break  # a later helper may use this one: stop here, the run loads this and the rest
            ns_standins = dict(stand_ins)
            ns_standins["helpers"] = ns
            setattr(ns, name, module)
            self._mods[name] = (spec.get("sha256"), module, ns_standins)

    def _stand_in(self, name):
        # Before the run it raises; once the run has attached the real API it forwards, so a helper that bound the name
        # at import time (`_call = call`, a default argument) still reaches the real function.
        def stand_in(*args, **kwargs):
            real = self._real.get(name)
            if real is None:
                raise _PreloadUnavailable(name)
            return real(*args, **kwargs)

        stand_in.__name__ = name
        return stand_in

    def take(self, name, sha256):
        entry = self._mods.pop(name, None)
        if entry is None or not sha256 or entry[0] != sha256:
            return None
        return entry

    def attach(self, entry, env):
        _, module, stand_ins = entry
        for key in stand_ins:
            if key in env and callable(env[key]):
                self._real[key] = env[key]
        scope = module.__dict__
        for key, value in env.items():
            if key in ("__builtins__", "__name__", "ToolError"):
                continue
            if key not in scope or scope[key] is stand_ins.get(key):
                scope[key] = value


# -- pure helpers over values (ported from oml's runner) ------------------------------------------------------------
# summarize needs `re` and diff needs `difflib`, imported inside the functions.

_PURE_SRC = r'''
def shape(value, depth=3, keys=12):
    """The structure of a value without its content: keys, types and sizes.

    ``shape({"ok": True, "out": "x" * 900, "rows": [{"id": 1}]})`` is
    ``{"ok": "bool", "out": "str[900]", "rows": {"list": 1, "of": {"id":
    "int"}}}``. Use it on a tool result before writing code that indexes it.
    """
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "bool"
    if isinstance(value, int):
        return "int"
    if isinstance(value, float):
        return "float"
    if isinstance(value, str):
        return "str[%d]" % len(value)
    if isinstance(value, dict):
        if depth <= 0:
            return "dict[%d keys]" % len(value)
        out = {}
        for name in list(value)[: max(1, int(keys))]:
            out[str(name)] = shape(value[name], depth - 1, keys)
        if len(value) > len(out):
            out["..."] = "+%d keys" % (len(value) - len(out))
        return out
    if isinstance(value, list) or isinstance(value, tuple):
        if not value:
            return "list[0]"
        if depth <= 0:
            return "list[%d]" % len(value)
        return {"list": len(value), "of": shape(value[0], depth - 1, keys)}
    return type(value).__name__


def pick(data, keys):
    """Project only ``keys`` from a dict or a list of dicts."""
    if isinstance(keys, str):
        wanted = [k.strip() for k in keys.split(",") if k.strip()]
    else:
        wanted = list(keys)
    if isinstance(data, dict):
        return {k: data[k] for k in wanted if k in data}
    if isinstance(data, list) or isinstance(data, tuple):
        return [{k: row[k] for k in wanted if k in row} if isinstance(row, dict) else row for row in data]
    return data


def table(rows, cols=None, format="compact"):
    """Pack a list of dicts into a token-efficient table.

    - ``format="compact"`` (default): ``{"cols": [...], "rows": [[...]]}``,
      avoiding repeated keys on every row.
    - ``format="tsv"``: tab-separated string with header.
    - ``format="markdown"``: Markdown table string.
    """
    rows = list(rows or [])
    if cols is None:
        seen = []
        seen_set = set()
        for row in rows:
            if isinstance(row, dict):
                for k in row.keys():
                    ks = str(k)
                    if ks not in seen_set:
                        seen_set.add(ks)
                        seen.append(ks)
        cols = seen
    else:
        cols = [str(c) for c in cols]
    matrix = []
    for row in rows:
        if isinstance(row, dict):
            matrix.append([row.get(c) for c in cols])
        elif isinstance(row, list) or isinstance(row, tuple):
            matrix.append(list(row[:len(cols)]))
        else:
            matrix.append([row])
    fmt = str(format or "compact").lower()
    if fmt == "tsv":
        lines = ["\t".join(cols)]
        for r in matrix:
            lines.append("\t".join("" if v is None else str(v).replace("\t", " ").replace("\n", "\\n") for v in r))
        return "\n".join(lines)
    if fmt == "markdown" or fmt == "md":
        lines = ["| " + " | ".join(cols) + " |", "| " + " | ".join(["---"] * len(cols)) + " |"]
        for r in matrix:
            lines.append("| " + " | ".join("" if v is None else str(v).replace("|", "\\|").replace("\n", " ") for v in r) + " |")
        return "\n".join(lines)
    return {"cols": cols, "rows": matrix}


def compact(value, max_chars=2000, keep=3):
    """Deterministic, token-saving rendering of a value (tool results, rows, logs).

    Lists and dicts longer than 2 * keep entries show the first and last keep entries
    with an explicit "... (+N omitted) ..." marker between them; multi-line text keeps
    the first and last keep lines with the same marker; the whole rendering is finally
    middle-trimmed to max_chars. Dict keys are rendered in sorted order, so the text
    depends on the value alone - never on insertion order - and both guest tiers
    produce byte-identical output. Single-line strings render JSON-quoted; multi-line
    strings render raw so the line structure stays visible.
    """
    return _compact_trim(_compact_render(value, 0, keep), max_chars)


def _compact_render(v, depth, keep):
    if v is None:
        return "null"
    if v is True:
        return "true"
    if v is False:
        return "false"
    if isinstance(v, int):
        return str(v)
    if isinstance(v, float):
        return str(v)  # both VMs render floats with the CPython shortest round-trip repr (a test pins this)
    if isinstance(v, str):
        return _compact_text(v, keep)
    if isinstance(v, dict):
        if depth >= 6:
            return "dict[%d keys]" % len(v)
        by = {}
        for k in v.keys():
            by[str(k)] = k
        names = list(by.keys())
        names.sort()
        parts = []
        if len(names) <= keep * 2:
            for name in names:
                parts.append(_compact_quote(name) + ": " + _compact_render(v[by[name]], depth + 1, keep))
        else:
            for name in names[:keep]:
                parts.append(_compact_quote(name) + ": " + _compact_render(v[by[name]], depth + 1, keep))
            parts.append(_compact_quote("... (+%d omitted) ..." % (len(names) - keep * 2)))
            for name in names[len(names) - keep:]:
                parts.append(_compact_quote(name) + ": " + _compact_render(v[by[name]], depth + 1, keep))
        return "{" + ", ".join(parts) + "}"
    if isinstance(v, list) or isinstance(v, tuple):
        if depth >= 6:
            return "list[%d]" % len(v)
        n = len(v)
        parts = []
        if n <= keep * 2:
            for item in v:
                parts.append(_compact_render(item, depth + 1, keep))
        else:
            for item in v[:keep]:
                parts.append(_compact_render(item, depth + 1, keep))
            parts.append(_compact_quote("... (+%d omitted) ..." % (n - keep * 2)))
            for item in v[n - keep:]:
                parts.append(_compact_render(item, depth + 1, keep))
        return "[" + ", ".join(parts) + "]"
    return _compact_quote(str(v))


def _compact_text(s, keep):
    if "\n" in s:
        lines = s.split("\n")
        if len(lines) > keep * 2:
            middle = "... (+%d omitted) ..." % (len(lines) - keep * 2)
            return "\n".join(lines[:keep] + [middle] + lines[len(lines) - keep:])
        return s
    return _compact_quote(s)


def _compact_quote(s):
    out = s.replace("\\", "\\\\").replace('"', '\\"')
    out = out.replace("\n", "\\n").replace("\r", "\\r").replace("\t", "\\t")
    return '"' + out + '"'


def _compact_trim(s, max_chars):
    n = len(s)
    if n <= max_chars:
        return s
    room = max_chars - 40
    if room < 10:
        room = 10
    head = room // 2
    tail = room - head
    return s[:head] + "... (+%d omitted) ..." % (n - room) + s[n - tail:]

'''

_PURE_CPY_SRC = r'''
_SIGNALS = (
    ("error", r"\berrors?\b|\bfatal\b|\bexception\b|Traceback"),
    ("failure", r"\bfail(ed|ure|ures|s|ing)?\b"),
    ("warning", r"\bwarn(ing|ings)?\b"),
    ("timeout", r"\btime(d)?[ -]?out\b"),
)


def _clip(row, width):
    return row if len(row) <= width else row[:width] + " ...[+%d chars]" % (len(row) - width)


def summarize(text, patterns=None, head=3, tail=5, limit=5, width=200):
    """A small, structured summary of long text output.

    Returns ``{"chars", "lines", "head": [...], "tail": [...], "counts":
    {name: n}, "matches": {name: [first lines]}}``. ``patterns`` maps a name
    to a regular expression; by default it counts lines that mention errors,
    failures, warnings and timeouts (case-insensitive). ``matches`` holds the
    first ``limit`` lines per pattern, and every line is cut to ``width``.
    """
    import re
    body = "\n".join(text) if isinstance(text, (list, tuple)) else ("" if text is None else str(text))
    rows = [row for row in body.splitlines() if row.strip()]
    if patterns is None:
        wanted = list(_SIGNALS)
        flags = re.IGNORECASE
    else:
        wanted = list(patterns.items()) if isinstance(patterns, dict) else [(str(p), p) for p in patterns]
        flags = 0
    counts = {}
    matches = {}
    for name, pattern in wanted:
        matcher = re.compile(pattern, flags)
        found = [row for row in rows if matcher.search(row)]
        counts[name] = len(found)
        if found:
            matches[name] = [_clip(row, width) for row in found[: max(0, int(limit))]]
    head, tail = max(0, int(head)), max(0, int(tail))
    if head + tail >= len(rows):
        first, last = rows, []
    else:
        first, last = rows[:head], rows[len(rows) - tail:] if tail else []
    return {
        "chars": len(body),
        "lines": len(rows),
        "head": [_clip(row, width) for row in first],
        "tail": [_clip(row, width) for row in last],
        "counts": counts,
        "matches": matches,
    }


def _diff_walk(a, b, prefix, changes):
    if type(a) is not type(b) and not (isinstance(a, (int, float)) and not isinstance(a, bool) and isinstance(b, (int, float)) and not isinstance(b, bool)):
        changes.append({"path": prefix or "$", "before": a, "after": b})
        return
    if isinstance(a, dict):
        for k in sorted(set(a) | set(b), key=lambda x: str(x)):
            sub = ("%s.%s" % (prefix, k)) if prefix else str(k)
            if k not in a:
                changes.append({"path": sub, "added": b[k]})
            elif k not in b:
                changes.append({"path": sub, "removed": a[k]})
            else:
                _diff_walk(a[k], b[k], sub, changes)
        return
    if isinstance(a, list):
        common = min(len(a), len(b))
        for i in range(common):
            sub = "%s.%d" % (prefix, i) if prefix else str(i)
            _diff_walk(a[i], b[i], sub, changes)
        for i in range(common, len(b)):
            sub = "%s.%d" % (prefix, i) if prefix else str(i)
            changes.append({"path": sub, "added": b[i]})
        for i in range(common, len(a)):
            sub = "%s.%d" % (prefix, i) if prefix else str(i)
            changes.append({"path": sub, "removed": a[i]})
        return
    if a != b:
        changes.append({"path": prefix or "$", "before": a, "after": b})


def diff(a, b, limit=50):
    """Compact structural diff for dicts/lists or unified diff for strings."""
    limit = max(1, int(limit))
    if isinstance(a, str) and isinstance(b, str):
        import difflib
        lines = list(difflib.unified_diff(a.splitlines(), b.splitlines(), fromfile="before", tofile="after", lineterm=""))
        out = _Listing(lines[:limit])
        out.total = len(lines)
        out.more = max(0, len(lines) - limit)
        return out
    changes = []
    _diff_walk(a, b, "", changes)
    out = _Listing(changes[:limit])
    out.total = len(changes)
    out.more = max(0, len(changes) - limit)
    return out
'''

# -- what a run reports besides its result (the host asks for it in the run context; compiled only when asked) --------

_REPORT_SRC = r'''
def _result_default(value):
    if isinstance(value, (set, frozenset)):
        try:
            return sorted(value)
        except TypeError:
            return list(value)
    raise TypeError("not JSON-serializable")


def repr_of(value, cap):
    """The repr of a value, cut at ``cap`` characters."""
    try:
        text = repr(value)
    except Exception:
        text = "<%s: repr failed>" % type(value).__name__
    if len(text) > cap:
        text = text[:cap] + "... [repr cut at %d chars]" % cap
    return text


def encode_result(value, cap):
    """(json value, was_repr). A value JSON cannot hold comes back as its
    repr, flagged, rather than failing a program that already did its work."""
    try:
        return json.loads(json.dumps(value, default=_result_default, allow_nan=False)), False
    except (TypeError, ValueError):
        return repr_of(value, cap), True


def finish(ctx, value, code, env, notes_in):
    """The end of a run that has a run context: the JSON result, and what is reported besides it (repr, notes,
    session) in one call that the host records. Returns the JSON result."""
    report = {}
    repr_chars = int(ctx.get("repr") or 0)
    if repr_chars > 0:
        # As oml shows a result: the JSON, or the repr in its place when the value is not JSON (flagged), and the
        # repr itself either way.
        result, was_repr = encode_result(value, repr_chars)
        report["repr"] = repr_of(value, repr_chars)
        if was_repr:
            report["isRepr"] = True
    else:
        result = jsonable(value)
    if ctx.get("notes"):
        # Notes about the run: a result lost to a trailing block, and the text typed --arg numbers were read as.
        notes = []
        if result is None:
            lost = lost_value_note(code, ctx.get("rules"))
            if lost:
                notes.append(lost)
        notes.extend(notes_in)
        if notes:
            report["notes"] = [str(note)[:600] for note in notes[:5]]
    if "session" in ctx:
        # The session the host passed in, as the program left it (a dict with text keys and JSON values).
        sname = ctx.get("sname") or "session"
        kept = env.get(sname)
        if not isinstance(kept, dict):
            raise TypeError("%s must be a dict, not %s" % (sname, type(kept).__name__))
        for key in kept:
            if not isinstance(key, str):
                raise TypeError("%s keys must be strings, got %r" % (sname, key))
        report["session"] = jsonable(kept)
    if report:
        _HOLD["report"] = report  # rides in the done frame
    return result


def report_failure(ctx, env, initial):
    kept, reprs, omitted = snapshot(env, initial, int(ctx["vars"]))
    report = {}
    if kept:
        report["vars"] = kept
    if reprs:
        report["reprs"] = reprs
    if omitted:
        report["omitted"] = omitted
    if report:
        _HOLD["report"] = report  # rides in the done frame


def prepare(env, ns, inject, helpers, stubs):
    """Put the host's names into the program's globals: the public names a helper module defines (``inject``) and
    ``ns`` (name -> JSON value). The guest API is never replaced (the pure helpers, which are only stubs, may be): a
    helper's own copy of it is skipped, and a name from ``ns`` that collides with it is an error."""
    if inject:
        module = getattr(helpers, inject, None)
        if module is None:
            raise ValueError("no helper module %r to inject" % (inject,))
        for name, value in list(vars(module).items()):
            if name.startswith("_") or isinstance(value, types.ModuleType):
                continue
            if name in env and (env[name] is value or name not in stubs):
                continue
            env[name] = value
    for name, value in (ns or {}).items():
        if name in env and name not in stubs:
            raise ValueError("namespace name %r is part of the guest API; pick another name" % (name,))
        env[name] = value


def snapshot(namespace, initial, budget):
    """The top-level variables of a program that failed: (json values, reprs, left out).

    A program that dies on its last call has usually done its work already: the results sit in its variables. They
    are sent to the host, smallest first, up to ``budget`` characters. A value JSON cannot hold goes as its repr (cut
    to 200 characters); names of the API, modules, functions and classes are not the program's data and stay out.
    """
    encoded = {}
    reprs = {}
    for name, value in list(namespace.items()):
        if not isinstance(name, str) or name.startswith("_"):
            continue
        if name in initial and initial[name] is value:
            continue  # part of the API, not the program's
        if isinstance(value, (types.ModuleType, types.FunctionType, types.BuiltinFunctionType, type)):
            continue
        try:
            encoded[name] = json.dumps(value, default=_result_default, allow_nan=False)
        except (TypeError, ValueError, RecursionError):
            reprs[name] = repr_of(value, 200)
    kept = {}
    kept_reprs = {}
    omitted = []
    used = 0
    sizes = dict((name, len(text)) for name, text in encoded.items())
    sizes.update((name, len(text)) for name, text in reprs.items())
    for name in sorted(sizes, key=lambda key: (sizes[key], key)):
        size = sizes[name]
        if used + size > budget:
            omitted.append({"name": name, "chars": size})
            continue
        used += size
        if name in encoded:
            kept[name] = json.loads(encoded[name])
        else:
            kept_reprs[name] = reprs[name]
    return kept, kept_reprs, omitted


_BLOCKS = (ast.If, ast.With, ast.Try, ast.For, ast.While) + ((ast.TryStar,) if hasattr(ast, "TryStar") else ())


def _ends_in_value(block):
    # A call is there for its effect (print, a tool call); a name, a dict or a sum is there to be the result.
    return bool(block) and isinstance(block[-1], ast.Expr) and not isinstance(block[-1].value, ast.Call)


def _lost_in(node):
    if not isinstance(node, _BLOCKS):
        return False  # a def or a class ends in a body too, and nobody expects its value
    blocks = [node.body, getattr(node, "orelse", None) or [], getattr(node, "finalbody", None) or []]
    blocks += [handler.body for handler in getattr(node, "handlers", None) or []]
    if any(_ends_in_value(block) for block in blocks):
        return True
    return any(block and _lost_in(block[-1]) for block in blocks)


def lost_value_note(code, rules=None):
    """The note for a program that ends with a block (a loop, an if, a with, a try) whose last statement is a bare
    value: only a trailing expression of the program itself is its result here, so that value is lost and the
    result is null. A program written that way expected it to count. Ported from oml's runner, which also keeps the
    value of a trailing if, with or try; this runner does not, so those are noted too (unless the host switched on
    the "value" rule, which keeps them: then only a trailing loop is noted)."""
    try:
        tree = ast.parse(code, "<codemode>", "exec")
    except SyntaxError:
        return None
    if rules and "value" in rules and tree.body and not isinstance(tree.body[-1], (ast.For, ast.While)):
        return None
    if tree.body and _lost_in(tree.body[-1]):
        return (
            "The result is null: the program ends with a block whose value is not the result. A value at the end "
            "of a loop (for, while), an if, a with or a try block does not count. Assign "
            "it to a name and end the program with that name on its own line, or write return VALUE."
        )
    return None
'''


# -- the catalog: describe for many tools, catalog(), snippet() (one host round trip each; compiled on first use) ----

_CATALOG_SRC = r'''
def describe_many(targets, compact=True):
    """One host round trip for several targets: {target: info}. A tool gives its path, typed signature, short
    description, policy and (compact) a one-line text per parameter, or (compact=False) the full description, the
    JSON Schema and the stub; a namespace gives its tools. A target that does not exist gives {"error": {...}} in
    its place, so one bad name does not lose the rest."""
    names = [str(t) for t in targets]
    if not names:
        return {}
    reply = chan.request({"op": "call", "tool": "$catalog.describe", "args": {"targets": names, "compact": bool(compact)}})
    return reply.get("result") or {}


def describe(target, compact=None):
    """describe() for a list of targets, or with compact=True (compact is then the default for a list)."""
    if isinstance(target, (list, tuple)):
        return describe_many(target, True if compact is None else compact)
    info = describe_many([target], True)[str(target)]
    if "error" in info:
        err = info["error"]
        raise ToolError(err.get("type", "UnknownTool"), err.get("message", ""))
    return info


def catalog(namespace=None):
    """Compact metadata for every tool (or one namespace), to filter in Python: path, connector, name, policy,
    params, required, description."""
    args = {} if namespace is None else {"namespace": str(namespace)}
    return chan.request({"op": "call", "tool": "$catalog.list", "args": args}).get("result") or []


def snippet(tool):
    """A call of the tool to start from: its typed signature as a comment, then the call with the required
    arguments as placeholders."""
    return chan.request({"op": "call", "tool": "$catalog.snippet", "args": {"tool": str(tool)}}).get("result")
'''

# -- numbers given with --arg, which remember their text (ported from oml's runner; compiled only when a run has any) --

_ARGTEXT_SRC = r'''
_arg_warned = set()


class _ArgText(object):
    """The text side of a number given with ``--arg NAME=VALUE``.

    ``--arg`` reads a value as JSON when it is valid JSON, so ``--arg n=1.50``
    gives the number 1.5. A program written for that is unchanged: the value
    is a number in arithmetic, ordering, ``range()``, truth, hashing and as a
    key. A program that expected the text does not go wrong without a word:
    ``==`` with a ``str``, ``str()``, an f-string, ``len``, indexing,
    iteration, ``+`` with text and the methods of text use the text as it
    was typed. The first time the text side changes an answer or makes
    something work, the run gets a note for that name.
    """

    def _arg_init(self, text, name):
        self._text = text
        self._name = name

    def _warn(self, how):
        name = getattr(self, "_name", "") or "?"
        if name in _arg_warned:
            return
        _arg_warned.add(name)
        text = getattr(self, "_text", "")
        read = "the number %r" % (self._number(self),)
        _notes.append(
            "args[%r] was given as --arg %s=%s and read as %s; %s, so the text %r was used. "
            "--arg-text %s=%s gives the text every time."
            % (name, name, text, read, how, text, name, text)
        )

    def __str__(self):
        return self._text

    def __format__(self, spec):
        if not spec:
            return self._text
        return self._number.__format__(self, spec)

    def __eq__(self, other):
        if isinstance(other, str):
            equal = self._text == other
            if equal:
                self._warn("it was compared with the text %r and found equal" % (other,))
            return equal
        return self._number.__eq__(self, other)

    def __ne__(self, other):
        if isinstance(other, str):
            return not self.__eq__(other)
        return self._number.__ne__(self, other)

    def __len__(self):
        self._warn("len() was taken of it")
        return len(self._text)

    def __getitem__(self, key):
        self._warn("it was indexed or sliced")
        return self._text[key]

    def __iter__(self):
        self._warn("it was looped over")
        return iter(self._text)

    def __contains__(self, item):
        self._warn("'in' looked inside it")
        return item in self._text

    def __add__(self, other):
        if isinstance(other, str):
            self._warn("text was added to it")
            return self._text + other
        return self._number.__add__(self, other)

    def __radd__(self, other):
        if isinstance(other, str):
            self._warn("it was added to text")
            return other + self._text
        return self._number.__radd__(self, other)

    def __getattr__(self, attr):
        # Only for a name the number does not have: .split, .strip, .lower...
        if attr.startswith("_"):
            raise AttributeError(attr)
        try:
            found = getattr(self.__dict__["_text"], attr)
        except (KeyError, AttributeError):
            raise AttributeError("%r object has no attribute %r" % (type(self).__name__, attr))
        self._warn("its .%s was used" % attr)
        return found


class ArgInt(_ArgText, int):
    """A whole number given with ``--arg``, which remembers its text."""

    _number = int

    def __new__(cls, value=0, text="", name=""):
        self = int.__new__(cls, value)
        self._arg_init(text or int.__repr__(self), name)
        return self

    __hash__ = int.__hash__
    __bool__ = int.__bool__


class ArgFloat(_ArgText, float):
    """A number with a fraction or an exponent given with ``--arg``, which
    remembers its text."""

    _number = float

    def __new__(cls, value=0.0, text="", name=""):
        self = float.__new__(cls, value)
        self._arg_init(text or float.__repr__(self), name)
        return self

    __hash__ = float.__hash__
    __bool__ = float.__bool__


def _read_as_nothing_note(name, text, value):
    """``true``, ``false`` and ``null`` from ``--arg`` stay real ``True``,
    ``False`` and ``None`` (a bool cannot be subclassed), so a program that
    expected the text is told, every run."""
    read = "nothing (None)" if value is None else "the boolean %r" % (value,)
    return (
        "args[%r] was given as --arg %s=%s and read as %s, so a comparison with the text (args[%r] == %r) is not "
        "true. Pass --arg-text %s=%s for the text, or --arg-json %s=%s for the %s without this note."
        % (name, name, text, read, name, text, name, text, name, text, "value" if value is None else "boolean")
    )


def typed_args(values, typed_text):
    """The ``args`` the program sees. ``typed_text`` maps a name given with
    ``--arg`` and read as a number, true, false or null to its text as
    typed. A number remembers it; true, false and null stay what they are,
    with a note."""
    out = dict(values or {})
    for name, text in (typed_text.items() if isinstance(typed_text, dict) else []):
        value = out.get(name)
        if not isinstance(text, str) or name not in out:
            continue
        if value is None or isinstance(value, bool):
            _notes.append(_read_as_nothing_note(name, text, value))
        elif isinstance(value, int):
            out[name] = ArgInt(value, text, name)
        elif isinstance(value, float):
            out[name] = ArgFloat(value, text, name)
    return out
'''

# -- oml's execution rules, opt-in from the run context ("rules": return, value, exit; ported from oml's runner) -------------

_RULES_SRC = r'''
_RETURN_NAME = "__codemode_return"  # names start with _: never among the kept variables
_VALUE_NAME = "__codemode_value"
_VALUE_BLOCKS = (ast.If, ast.With, ast.Try) + ((ast.TryStar,) if hasattr(ast, "TryStar") else ())
_EXIT_HINT = "Do not call exit(); end the program with an expression, or with return VALUE."


class _Return(BaseException):
    """A top-level ``return``. Not an Exception, so ``except Exception`` in the program does not stop it; ``finally`` runs."""

    def __init__(self, value=None):
        BaseException.__init__(self)
        self.value = value


class _TopLevelReturns(ast.NodeTransformer):
    """``return X`` in top-level code (inside an if, loop, with or try too) becomes ``raise __codemode_return(X)``.
    A function, a lambda or a class keeps its own returns."""

    def _leave(self, node):
        return node

    visit_FunctionDef = visit_AsyncFunctionDef = visit_Lambda = visit_ClassDef = _leave

    def visit_Try(self, node):
        # A bare except or except BaseException would catch the return; a first handler that raises it again keeps it
        # from every handler of the program. (try/except* is left alone: it cannot be done there.)
        self.generic_visit(node)
        if node.handlers:
            again = ast.ExceptHandler(type=ast.Name(id=_RETURN_NAME, ctx=ast.Load()), name=None,
                                      body=[ast.Raise(exc=None, cause=None)])
            node.handlers.insert(0, ast.copy_location(again, node.handlers[0]))
        return node

    def visit_Return(self, node):
        call = ast.Call(func=ast.Name(id=_RETURN_NAME, ctx=ast.Load()), args=[node.value] if node.value is not None else [],
                        keywords=[])
        return ast.copy_location(ast.Raise(exc=call, cause=None), node)


def _branches(node):
    """The blocks of a trailing if, with or try whose value is the result: the one that ran last (the else of a try that has one)."""
    if isinstance(node, ast.If):
        return [node.body, node.orelse] if node.orelse else [node.body]
    if isinstance(node, ast.With):
        return [node.body]
    handlers = [handler.body for handler in node.handlers]
    return [node.orelse] + handlers if node.orelse else [node.body] + handlers


def _keep_branch_values(node):
    """Rewrite a trailing block so the branch that runs stores its value (a branch that ends in anything else gives None)."""
    for block in _branches(node):
        last = block[-1]
        if isinstance(last, ast.Expr):
            store = ast.Assign(targets=[ast.Name(id=_VALUE_NAME, ctx=ast.Store())], value=last.value)
            block[-1] = ast.copy_location(store, last)
        elif isinstance(last, _VALUE_BLOCKS):
            _keep_branch_values(last)
        else:
            store = ast.Assign(targets=[ast.Name(id=_VALUE_NAME, ctx=ast.Store())], value=ast.Constant(value=None))
            block.append(ast.copy_location(store, last))


def execute(code, env, rules):
    """Run the program with the rules the host switched on, and give its value: a top-level ``return`` anywhere ("return"),
    the value of a trailing if, with or try ("value"), exit() as an outcome ("exit"). Without a ``return``, a variable
    named ``result`` is the value, as in the default rules."""
    tree = ast.parse(code, "<codemode>", "exec")
    if "return" in rules:
        _TopLevelReturns().visit(tree)
    last = None
    if tree.body and isinstance(tree.body[-1], ast.Expr):
        last = tree.body.pop()
    elif "value" in rules and tree.body and isinstance(tree.body[-1], _VALUE_BLOCKS):
        _keep_branch_values(tree.body[-1])
    ast.fix_missing_locations(tree)
    env[_RETURN_NAME] = _Return
    env[_VALUE_NAME] = None
    try:
        exec(compile(tree, "<codemode>", "exec"), env, env)
        value = eval(compile(ast.Expression(last.value), "<codemode>", "eval"), env, env) if last is not None else env[_VALUE_NAME]
    except _Return as done:
        return done.value
    except SystemExit as exc:
        if "exit" not in rules:
            raise
        raise ToolError("SystemExit", str(exc), _EXIT_HINT)
    return env["result"] if "result" in env else value
'''

# name -> the source it lives in; the runner's _LAZY_NAMES maps each program-visible name to one of these keys.
_LAZY_SOURCES = {
    "pure": _PURE_SRC, "cpy": _PURE_CPY_SRC, "report": _REPORT_SRC, "catalog": _CATALOG_SRC, "argtext": _ARGTEXT_SRC,
    "rules": _RULES_SRC,
}
_lazy_modules = {}


def lazy(which):
    module = _lazy_modules.get(which)
    if module is None:
        module = _lazy_modules[which] = _lazy_module(
            which, _LAZY_SOURCES[which], json=json, types=types, ast=ast, ToolError=ToolError,
            _Listing=_Listing, chan=_HOLD.get("chan"), jsonable=_jsonable, _HOLD=_HOLD, _notes=_NOTES)
    return module
