#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Standalone Python guest runner for OmlCodeMode (stdlib-only, Python 3.8+).

Speaks the OmlCodeMode NDJSON v1 stdio protocol (distinct from codemode-runtime 0.5.0's
bootstrap init/ready/step/state protocol):
  Host -> Guest : {"op":"run","code":"...","args":{...},"helpers":[{"name":"oml","source":"..."}]}
                    args (optional, default {}) is the program's typed arguments: the program sees it as the dict `args`.
                    helpers (optional) are host-injected modules: each runs in its own namespace with this same API and is
                    reachable as helpers.<name> (loaded in order, so a later one can use an earlier one).
  Guest -> Host : {"op":"call","id":1,"tool":"ns.tool","args":{...}}
                  {"op":"call_batch","id":2,"calls":[{"tool":"...","args":{...}},...]}
                    -> {"id":2,"ok":true,"results":[{"ok":true,"value":...},{"ok":false,"error":{...}}]}
                  {"op":"search","id":3,"query":"...","namespace":null,"limit":20}
                  {"op":"describe","id":4,"target":"ns.tool"}
                    -> path, signature, description, policy, plus typed, summary, schema, stub, params
                  Guest helpers built on these: ns.tool(...) (keyword, dict or positional per the stub),
                  call, call_batch, search, describe, search_tools(query, namespace, limit, detail).
                  parallel(calls, on_error="raise"|"return") / call_batch: return_errors=True is an alias of on_error="return"
                    (False of "raise"); both given with conflicting values is a ValueError.
                  Skills (read-only; both go over the call op as reserved "$skills.*" paths, each with a Seq and
                  a log entry; the log keeps the skill name and the SHA-256 of its source):
                    skills(query="") -> [{"name","description"}]
                    use_skill("name") -> module of the skill's functions, run in a fresh namespace with this API
                  Steps (two reserved call paths, "$step.get" and "$step.put", see StepTools on the host):
                    step(name, fn) -> the JSON form of fn()'s result; a step the run already finished returns its stored
                      result (and restores `state`) without running fn again; names must be unique per program
                    state -> a small dict saved with each finished step and restored on a resumed pass
                  {"op":"log","stream":"stdout","text":"..."}
                  {"op":"done","ok":true,"result":...}
"""

import ast
import io
import json
import os
import queue
import re
import sys
import threading
import traceback
import types

_LOG_FLUSH_AT = 8192
_LOG_FRAME = 32768
_UNSET = object()  # "argument not given" marker (None and False are real values)


class _Listing(list):
    """A list of lines that carries .total and .more (see grep)."""

    total = 0
    more = 0


class ToolError(Exception):
    """Raised when a host tool call fails, is unknown, or is denied by policy."""

    def __init__(self, kind, message, hint=""):
        super(ToolError, self).__init__("%s: %s" % (kind, message))
        self.kind = kind
        self.message = message
        self.hint = hint


class _Channel(object):
    def __init__(self):
        fd_in = os.dup(0)
        fd_out = os.dup(1)
        null_fd = os.open(os.devnull, os.O_RDONLY)
        os.dup2(null_fd, 0)
        os.close(null_fd)
        os.dup2(2, 1)
        self._in = os.fdopen(fd_in, "rb")
        self._out = os.fdopen(fd_out, "wb", 0)
        self._lock = threading.RLock()
        self._inbox = queue.Queue()
        self._next = 0
        reader = threading.Thread(target=self._read_loop, name="codemode-reader")
        reader.daemon = True
        reader.start()

    def _read_loop(self):
        while True:
            try:
                line = self._in.readline()
            except (OSError, ValueError):
                line = b""
            if not line:
                os._exit(70)
            try:
                frame = json.loads(line.decode("utf-8"))
            except ValueError:
                os._exit(71)
            self._inbox.put(frame)

    def send(self, frame):
        data = (json.dumps(frame, separators=(",", ":"), allow_nan=False) + "\n").encode("utf-8")
        view = memoryview(data)
        with self._lock:
            while len(view):
                written = self._out.write(view)
                view = view[written:]

    def recv(self):
        return self._inbox.get()

    def request(self, frame):
        with self._lock:
            self._next += 1
            req_id = self._next
            frame["id"] = req_id
            self.send(frame)
            reply = self.recv()
        if reply.get("id") != req_id:
            raise RuntimeError("protocol error: reply id mismatch")
        if not reply.get("ok"):
            err = reply.get("error") or {}
            raise ToolError(
                err.get("type", "ToolError"),
                err.get("message", ""),
                err.get("hint", ""),
            )
        return reply


class _LogStream(io.TextIOBase):
    def __init__(self, channel, stream_name):
        super(_LogStream, self).__init__()
        self._channel = channel
        self._name = stream_name
        self._parts = []
        self._size = 0

    def writable(self):
        return True

    def isatty(self):
        return False

    # Programs read sys.stdout.encoding / errors: report what the host decodes (UTF-8) instead of None.
    @property
    def encoding(self):
        return "utf-8"

    @property
    def errors(self):
        return "replace"

    def reconfigure(self, **kwargs):
        pass

    def write(self, text):
        if not isinstance(text, str):
            raise TypeError("write() argument must be str")
        self._parts.append(text)
        self._size += len(text)
        if "\n" in text or self._size >= _LOG_FLUSH_AT:
            self.flush()
        return len(text)

    def flush(self):
        if not self._parts:
            return
        text = "".join(self._parts)
        self._parts = []
        self._size = 0
        for i in range(0, len(text), _LOG_FRAME):
            self._channel.send({"op": "log", "stream": self._name, "text": text[i:i + _LOG_FRAME]})


def _jsonable(value):
    return json.loads(json.dumps(value, allow_nan=False))


_PY_KEYWORDS = frozenset((
    "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
    "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
    "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
))


def _is_identifier(name):
    # Must agree with StubGenerator.IsIdentifier on the host: ASCII only, not a keyword.
    if not name or name in _PY_KEYWORDS:
        return False
    for i, ch in enumerate(name):
        alpha = ("a" <= ch <= "z") or ("A" <= ch <= "Z") or ch == "_"
        digit = "0" <= ch <= "9"
        if not (alpha or (digit and i > 0)):
            return False
    return True


def _sanitize(name):
    # Must agree with StubGenerator.SanitizeName on the host.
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


class _NamespaceProxy(object):
    def __init__(self, ns_name, channel):
        self._ns = ns_name
        self._channel = channel
        self._alias = None

    def _aliases(self):
        # Tools whose names are not Python identifiers are reachable under a sanitized name
        # (the same rule as StubGenerator.ResolveFunctionNames). Looked up once, on first use.
        if self._alias is None:
            hits = self._channel.request({
                "op": "search", "query": "", "namespace": self._ns, "limit": 200,
            }).get("result", [])
            names = [h.get("path", "").split(".", 1)[-1] for h in hits]
            taken = set(n for n in names if _is_identifier(n))
            alias = {}
            for n in names:
                if _is_identifier(n):
                    continue
                cand = _sanitize(n)
                if cand not in taken:
                    taken.add(cand)
                    alias[cand] = n
            self._alias = alias
        return self._alias

    def __getattr__(self, tool_name):
        if tool_name.startswith("__"):
            raise AttributeError(tool_name)
        real = self._aliases().get(tool_name, tool_name)
        path = "%s.%s" % (self._ns, real)
        channel = self._channel

        def _invoke(*pos, **kwargs):
            payload = {}
            if len(pos) == 1 and isinstance(pos[0], dict):
                payload = dict(pos[0])
            elif pos:
                # Positional arguments follow the stub: required first, then optional.
                names = channel.request({"op": "describe", "target": path}).get("result", {}).get("params", [])
                if len(pos) > len(names):
                    raise TypeError("%s takes at most %d positional arguments (%d given)" % (path, len(names), len(pos)))
                payload = dict(zip(names, pos))
            elif isinstance(kwargs.get("args"), dict):
                payload = dict(kwargs.pop("args"))
            if kwargs:
                payload.update(kwargs)
            reply = channel.request({
                "op": "call",
                "tool": path,
                "args": _jsonable(payload),
            })
            return reply.get("result")

        return _invoke


def _has_top_level_return(tree):
    for node in tree.body:
        if isinstance(node, ast.Return):
            return True
    return False


def _execute_code(code, env):
    tree = ast.parse(code, filename="<codemode>", mode="exec")
    if _has_top_level_return(tree):
        fn_def = ast.FunctionDef(
            name="__codemode_main__",
            args=ast.arguments(
                posonlyargs=[],
                args=[],
                vararg=None,
                kwonlyargs=[],
                kw_defaults=[],
                kwarg=None,
                defaults=[],
            ),
            body=tree.body,
            decorator_list=[],
            returns=None,
        )
        mod = ast.Module(body=[fn_def], type_ignores=[])
        ast.fix_missing_locations(mod)
        exec(compile(mod, "<codemode>", "exec"), env, env)
        return env["__codemode_main__"]()

    last_expr_val = None
    if tree.body and isinstance(tree.body[-1], ast.Expr):
        last_expr = ast.Expression(body=tree.body[-1].value)
        tree.body = tree.body[:-1]
        ast.fix_missing_locations(tree)
        ast.fix_missing_locations(last_expr)
        if tree.body:
            exec(compile(tree, "<codemode>", "exec"), env, env)
        last_expr_val = eval(compile(last_expr, "<codemode>", "eval"), env, env)
    else:
        exec(compile(tree, "<codemode>", "exec"), env, env)

    if "result" in env:
        return env["result"]
    return last_expr_val


def main():
    chan = _Channel()
    stdout_log = _LogStream(chan, "stdout")
    stderr_log = _LogStream(chan, "stderr")
    sys.stdout = stdout_log
    sys.stderr = stderr_log

    while True:
        frame = chan.recv()
        if frame.get("op") == "run":
            code = frame.get("code", "")
            helper_specs = frame.get("helpers") or []
            program_args = frame.get("args")
            if not isinstance(program_args, dict):
                program_args = {}
            break

    def call(tool_path, args=None, **kwargs):
        payload = dict(args) if isinstance(args, dict) else {}
        if kwargs:
            payload.update(kwargs)
        reply = chan.request({
            "op": "call",
            "tool": str(tool_path),
            "args": _jsonable(payload),
        })
        return reply.get("result")

    def call_batch(calls, on_error=_UNSET, return_errors=_UNSET):
        # return_errors=True is an alias of on_error="return" (and False of "raise"); giving both with conflicting values is an error.
        if return_errors is not _UNSET:
            alias = "return" if return_errors else "raise"
            if on_error is not _UNSET and on_error != alias:
                raise ValueError("return_errors=%r conflicts with on_error=%r" % (return_errors, on_error))
            on_error = alias
        elif on_error is _UNSET:
            on_error = "raise"
        if on_error not in ("raise", "return"):
            raise ValueError("on_error must be 'raise' or 'return', not %r" % (on_error,))
        batch = []
        for entry in calls:
            if isinstance(entry, str):
                batch.append({"tool": entry, "args": {}})
            else:
                pair = tuple(entry)
                tool = str(pair[0])
                raw_args = pair[1] if len(pair) > 1 and pair[1] is not None else {}
                if not isinstance(raw_args, dict):
                    raise TypeError("arguments of %s must be a dict" % tool)
                batch.append({"tool": tool, "args": _jsonable(raw_args)})
        if not batch:
            return []
        reply = chan.request({"op": "call_batch", "calls": batch})
        outcomes = reply.get("results", [])
        values = []
        for item in outcomes:
            if isinstance(item, dict) and "ok" in item:
                if item.get("ok"):
                    values.append(item.get("value"))
                else:
                    err = item.get("error") or {}
                    t_err = ToolError(
                        err.get("type", "ToolError"),
                        err.get("message", ""),
                        err.get("hint", ""),
                    )
                    if on_error == "return":
                        values.append(t_err)
                    else:
                        raise t_err
            else:
                values.append(item)
        return values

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

    def search(query="", namespace=None, limit=20):
        req ={"op": "search", "query": str(query), "limit": int(limit)}
        if namespace is not None:
            req["namespace"] = str(namespace)
        return chan.request(req).get("result", [])

    def describe(target):
        return chan.request({"op": "describe", "target": str(target)}).get("result")

    def search_tools(query="", namespace=None, limit=20, detail="summary"):
        # Progressive disclosure: "names" -> ["ns.tool", ...]; "summary" -> path, typed signature,
        # one-line description, policy; "full" -> also the whole description, JSON Schema and Python stub.
        mode = str(detail).strip().lower().replace("-", "_").replace(" ", "_")
        if mode == "schema" or mode == "full_schema":
            mode = "full"
        if mode not in ("names", "summary", "full"):
            raise ValueError("detail must be 'names', 'summary' or 'full', not %r" % (detail,))
        hits = search(query, namespace, limit)
        if mode == "names":
            return [h.get("path", "") for h in hits]
        out = []
        for h in hits:
            d = describe(h.get("path", ""))
            item = {
                "path": d.get("path"),
                "signature": d.get("typed", d.get("signature")),
                "description": d.get("summary", "") if mode == "summary" else d.get("description", ""),
                "policy": d.get("policy"),
            }
            if mode == "full":
                item["schema"] = d.get("schema")
                item["stub"] = d.get("stub")
            out.append(item)
        return out

    def skills(query=""):
        # Saved skills as [{"name", "description"}], optionally filtered by a case-insensitive substring.
        listing = chan.request({"op": "call", "tool": "$skills.list", "args": {}}).get("result") or []
        needle = str(query).strip().lower()
        if needle:
            listing = [s for s in listing
                       if needle in s.get("name", "").lower() or needle in s.get("description", "").lower()]
        return listing

    def use_skill(name):
        # The host reads <home>/skills/<name>/skill.py (logged with its SHA-256); it runs here in a fresh
        # namespace with the same guest API. The result is a module: m = use_skill("x"); m.run(...).
        info = chan.request({"op": "call", "tool": "$skills.load", "args": {"name": str(name)}}).get("result") or {}
        skill_name = info.get("name", str(name))
        module = types.ModuleType(skill_name)
        module.__dict__.update(make_env())
        module.__dict__["__name__"] = skill_name
        exec(compile(info.get("source", ""), "<skill:%s>" % skill_name, "exec"), module.__dict__)
        return module

    program_state = {}

    def step(name, fn):
        # A named step whose JSON result is kept in the run's log. On a resumed pass (after an approval) and in verify a
        # finished step returns its stored result (and the state saved with it) without running fn again. The result is
        # the JSON form of fn's value on the first pass too, so a fresh pass and a resumed one hand the program the same data.
        if not isinstance(name, str) or not name:
            raise ValueError("step name must be a non-empty string, not %r" % (name,))
        if not callable(fn):
            raise TypeError("step(name, fn): fn must be callable")
        got = chan.request({"op": "call", "tool": "$step.get", "args": {"name": name}}).get("result") or {}
        if got.get("done"):
            program_state.clear()
            program_state.update(got.get("state") or {})
            return got.get("value")
        value = _jsonable(fn())
        chan.request({
            "op": "call",
            "tool": "$step.put",
            "args": {"name": name, "value": value, "state": _jsonable(program_state)},
        })
        return value

    proxies = {}
    # Host-injected helper modules: helpers.<name>. Each runs in a fresh namespace with this same API (and the helpers
    # loaded before it), so it has the program's reach and nothing more.
    helpers_ns = types.SimpleNamespace()

    def make_env():
        env = {
            "__builtins__": __builtins__,
            "__name__": "__codemode__",
            "ToolError": ToolError,
            "call": call,
            "call_batch": call_batch,
            "parallel": call_batch,
            "search": search,
            "search_tools": search_tools,
            "describe": describe,
            "skills": skills,
            "use_skill": use_skill,
        }
        if helper_specs:
            env["helpers"] = helpers_ns
        for ns, proxy in proxies.items():
            if ns not in env:
                env[ns] = proxy
        # args, step and state yield to a connector namespace of the same name, so existing programs are unaffected.
        for name, value in (
            ("args", program_args), ("step", step), ("state", program_state),
            ("repeat", repeat), ("grep", grep), ("head", head), ("tail", tail),
        ):
            if name not in env:
                env[name] = value
        return env

    try:
        catalog = search("", limit=200)
        for item in catalog:
            path = item.get("path", "")
            if "." in path:
                ns = path.split(".", 1)[0]
                if ns and ns not in proxies:
                    proxies[ns] = _NamespaceProxy(ns, chan)

        for spec in helper_specs:
            helper_name = str(spec.get("name", ""))
            module = types.ModuleType("helpers." + helper_name)
            module.__dict__.update(make_env())
            module.__dict__["__name__"] = "helpers." + helper_name
            exec(compile(spec.get("source", ""), "<helper:%s>" % helper_name, "exec"), module.__dict__)
            setattr(helpers_ns, helper_name, module)

        env = make_env()

        result = _execute_code(code, env)
        stdout_log.flush()
        stderr_log.flush()
        chan.send({"op": "done", "ok": True, "result": _jsonable(result)})
    except ToolError as exc:
        stdout_log.flush()
        stderr_log.flush()
        chan.send({
            "op": "done",
            "ok": False,
            "error": {
                "type": exc.kind,
                "message": exc.message,
                "hint": exc.hint,
                "traceback": traceback.format_exc(),
            },
        })
    except SyntaxError as exc:
        stdout_log.flush()
        stderr_log.flush()
        chan.send({
            "op": "done",
            "ok": False,
            "error": {
                "type": "SyntaxError",
                "message": "%s (line %s)" % (exc.msg, exc.lineno),
                "traceback": traceback.format_exc(),
            },
        })
    except Exception as exc:
        stdout_log.flush()
        stderr_log.flush()
        chan.send({
            "op": "done",
            "ok": False,
            "error": {
                "type": type(exc).__name__,
                "message": str(exc),
                "traceback": traceback.format_exc(),
            },
        })


if __name__ == "__main__":
    main()
