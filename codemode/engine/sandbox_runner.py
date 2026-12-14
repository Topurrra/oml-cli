#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Standalone Python guest runner for OmlCodeMode (stdlib-only, Python 3.8+).

Two files: this script, which every run needs, and sandbox_runner_lib.py in the same folder, which is read and compiled
only when a program (or the warm pool's preload) uses one of its features: shape, pick, table, summarize, diff,
describe([targets]), catalog, snippet, repeat, grep, head, tail, typed --arg text, the run context's report, helper preload.
CPython compiles a __main__ script on every start, so what a plain program never touches stays out of it. Keep both files together.

Speaks the OmlCodeMode NDJSON v1 stdio protocol (distinct from codemode-runtime 0.5.0's
bootstrap init/ready/step/state protocol):
  Host -> Guest : {"op":"preload","helpers":[{"name":"oml","sha256":"...","source":"..."}]}
                    optional, at most once, before the run frame (a warm pool sends it as soon as the guest starts): the
                    guest compiles and runs each helper module now and keeps it, so the run starts without that work. A
                    helper that cannot run yet (its top level calls the guest API, reads args, prints, or raises) is
                    dropped, and the run loads it from the run frame as usual. No reply.
                  {"op":"run","code":"...","args":{...},"ctx":{...},"helpers":[{"name":"oml","sha256":"...","source":"..."}]}
                    args (optional, default {}) is the program's typed arguments: the program sees it as the dict `args`.
                    ctx (optional) is the host's run context, which the program never sees: typed --arg text ("at"),
                    "repr", "notes", "vars" (budget), "session", "ns", "inject".
                    helpers (optional) are host-injected modules: each runs in its own namespace with this same API and is
                    reachable as helpers.<name> (loaded in order, so a later one can use an earlier one). A helper that was
                    preloaded with the same name and sha256 is reused as it is; otherwise it loads from `source`.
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
                  oml's program surface (all additive; see README "oml's program surface in the guest"):
                    call(path, args, on_error="return") gives a failed call's ToolError back as the value
                    summarize, shape, pick, table, diff: pure helpers, compiled on first use
                    describe([targets]) / describe_many, catalog(namespace), snippet(tool): reserved "$catalog.*" call
                      paths, read-only, no Seq and no log entry
                    run context: the run frame's "ctx" (see above). What the run reports besides its result rides in
                      the done frame's "report" object ({"repr","isRepr","notes","vars","reprs","omitted","session"}),
                      which the host records.
                  {"op":"log","stream":"stdout","text":"..."}
                  {"op":"done","ok":true,"result":...,"report":{...}}
"""

import ast
import io
import json
import os
import queue
import sys
import threading
import traceback
import types

_LOG_FLUSH_AT = 8192
_LOG_FRAME = 32768
_UNSET = object()  # "argument not given" marker (None and False are real values)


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
        if frame.get("op") == "done" and _HOLD.get("report"):
            frame["report"] = _HOLD["report"]  # what the run reports besides its result (see finish in the lib's _REPORT_SRC)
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


_NOTES = []  # lines for the host about this run (reported with the outcome; see finish in the lib's _REPORT_SRC)
_HOLD = {}  # the channel and call_batch, for the lib

# name -> the lib source it lives in (see sandbox_runner_lib.py). The program's namespace gets a small stub per name that
# loads the lib and compiles that source on first call.
_LAZY_NAMES = {
    "shape": "pure", "pick": "pure", "table": "pure", "compact": "pure", "summarize": "cpy", "diff": "cpy",
    "describe_many": "catalog", "catalog": "catalog", "snippet": "catalog",
}
_PY_KEYWORDS = frozenset((
    "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
    "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
    "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
))
_lib_module = []


def _lib():
    # sandbox_runner_lib.py sits next to this script; it is read and compiled once, on first use.
    if _lib_module:
        return _lib_module[0]
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "sandbox_runner_lib.py")
    try:
        with open(path, "rb") as handle:
            source = handle.read()
    except OSError as exc:
        raise RuntimeError("The guest runner library %s could not be read (%s): copy it next to sandbox_runner.py." % (path, exc))
    module = types.ModuleType("sandbox_runner_lib")
    module.__dict__.update(
        ToolError=ToolError, _jsonable=_jsonable, _HOLD=_HOLD, _NOTES=_NOTES, _LAZY_NAMES=_LAZY_NAMES,
        _PY_KEYWORDS=_PY_KEYWORDS)
    exec(compile(source, path, "exec"), module.__dict__)
    _lib_module.append(module)
    return module


def _lazy(which):
    return _lib().lazy(which)


def _stub(name, source):
    # What the program's namespace holds for a lib name: loads the lib (and compiles that source) on its first call.
    def stub(*args, **kwargs):
        lib = _lib()
        return (getattr(lib.lazy(source), name) if source else lib.tool(name))(*args, **kwargs)

    stub.__name__ = name
    return stub


# Always in the namespace (a connector namespace of the same name does not replace them); then the names that yield to one.
_LIB_FIXED = dict((name, _stub(name, None)) for name in ("search_tools", "skills", "use_skill"))
_LIB_SHARED = [(name, _stub(name, None)) for name in ("repeat", "grep", "head", "tail")]
_LIB_SHARED += [(name, _stub(name, source)) for name, source in _LAZY_NAMES.items()]


def _report_failure(run_ctx, env, initial):
    # The program's variables at the failure, when the host asked for them (the results of calls that finished often
    # sit in them). A courtesy: the error is the outcome, so nothing here may replace it.
    if run_ctx.get("vars") and env is not None:
        try:
            _lazy("report").report_failure(run_ctx, env, initial)
        except Exception:
            pass


def _is_identifier(name):
    # Must agree with StubGenerator.IsIdentifier on the host: ASCII only, not a keyword.
    return bool(name) and name.isascii() and name.isidentifier() and name not in _PY_KEYWORDS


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
                cand = _lib().sanitize(n)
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
                payload = _lib().positional(channel, path, pos)
            elif isinstance(kwargs.get("args"), dict) and "args" not in _lib().params(channel, path):
                # args={...} is the whole payload only when the tool has no real parameter called "args".
                payload = dict(kwargs.pop("args"))
            for k in kwargs:
                if k in payload:
                    raise TypeError("%s got multiple values for argument %r" % (path, k))
                payload[k] = kwargs[k]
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
    _HOLD["chan"] = chan
    stdout_log = _LogStream(chan, "stdout")
    stderr_log = _LogStream(chan, "stderr")
    sys.stdout = stdout_log
    sys.stderr = stderr_log

    preloaded = None  # the lib's Preloaded, made only when a preload frame comes
    while True:
        frame = chan.recv()
        op = frame.get("op")
        if op == "preload":
            try:
                if preloaded is None:
                    preloaded = _lib().Preloaded()
                preloaded.load(frame.get("helpers") or [])
            except Exception:
                pass  # a courtesy: the run loads its helpers from the run frame (and reports a missing lib if it needs it)
        elif op == "run":
            code = frame.get("code", "")
            helper_specs = frame.get("helpers") or []
            program_args = frame.get("args")
            if not isinstance(program_args, dict):
                program_args = {}
            # The host's run context (see RunContext on the host); the program never sees it.
            run_ctx = frame.get("ctx")
            if not isinstance(run_ctx, dict):
                run_ctx = {}
            break

    if run_ctx.get("at"):
        program_args = _lazy("argtext").typed_args(program_args, run_ctx["at"])

    def call(tool_path, args=None, on_error="raise", **kwargs):
        # on_error="return" gives a failed call's ToolError back as the value instead of raising it (as call_batch does);
        # check with isinstance(value, ToolError). A tool argument named on_error cannot be passed by keyword: use args={...}.
        if on_error not in ("raise", "return"):
            raise ValueError("on_error must be 'raise' or 'return', not %r" % (on_error,))
        payload = dict(args) if isinstance(args, dict) else {}
        if kwargs:
            payload.update(kwargs)
        try:
            reply = chan.request({
                "op": "call",
                "tool": str(tool_path),
                "args": _jsonable(payload),
            })
        except ToolError as exc:
            if on_error == "return":
                return exc
            raise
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

    _HOLD["call_batch"] = call_batch  # repeat() in the lib is built on it

    def search(query="", namespace=None, limit=20):
        req ={"op": "search", "query": str(query), "limit": int(limit)}
        if namespace is not None:
            req["namespace"] = str(namespace)
        return chan.request(req).get("result", [])

    def describe(target, compact=None):
        # A list of targets, or compact=True, is answered by describe_many in one round trip (see _CATALOG_SRC in the lib).
        if compact or isinstance(target, (list, tuple)):
            return _lazy("catalog").describe(target, compact)
        return chan.request({"op": "describe", "target": str(target)}).get("result")

    # search_tools, skills and use_skill live in the lib (they are rarely used): see _LIB_FIXED.
    _HOLD["search"] = search
    _HOLD["describe"] = describe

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
            "describe": describe,
        }
        env.update(_LIB_FIXED)
        if helper_specs:
            env["helpers"] = helpers_ns
        for ns, proxy in proxies.items():
            if ns not in env:
                env[ns] = proxy
        # args, step and state yield to a connector namespace of the same name, so existing programs are unaffected;
        # so do repeat, grep, head and tail, and the pure helpers and the catalog (a stub each, compiled on first call).
        shared = [("args", program_args), ("step", step), ("state", program_state)]
        if isinstance(run_ctx.get("session"), dict):
            if run_ctx.get("sname"):
                shared.insert(0, (run_ctx["sname"], run_ctx["session"]))  # a name the host chose is the session, even "state"
            else:
                shared.append(("session", run_ctx["session"]))
        for name, value in shared + _LIB_SHARED:
            if name not in env:
                env[name] = value
        return env

    _HOLD["make_env"] = make_env  # use_skill() in the lib runs a skill in a fresh copy of this API

    env = None
    initial = None
    try:
        listing = search("", limit=200)
        for item in listing:
            path = item.get("path", "")
            if "." in path:
                ns = path.split(".", 1)[0]
                if ns and ns not in proxies:
                    proxies[ns] = _NamespaceProxy(ns, chan)

        reuse = True  # a preloaded helper is reused only while every helper before it was too (it may have bound them)
        for spec in helper_specs:
            helper_name = str(spec.get("name", ""))
            entry = preloaded.take(helper_name, spec.get("sha256")) if reuse and preloaded is not None else None
            if entry is not None:
                module = entry[1]
                preloaded.attach(entry, make_env())
            else:
                reuse = False
                module = types.ModuleType("helpers." + helper_name)
                module.__dict__.update(make_env())
                module.__dict__["__name__"] = "helpers." + helper_name
                exec(compile(spec.get("source", ""), "<helper:%s>" % helper_name, "exec"), module.__dict__)
            setattr(helpers_ns, helper_name, module)

        env = make_env()
        if run_ctx.get("inject") or run_ctx.get("ns"):
            _lazy("report").prepare(env, run_ctx.get("ns"), run_ctx.get("inject"), helpers_ns, _LAZY_NAMES)
        initial = dict(env)

        value = _lazy("rules").execute(code, env, run_ctx["rules"]) if run_ctx.get("rules") else _execute_code(code, env)
        # With a run context the end of the run also reports repr, notes and session (see _REPORT_SRC in the lib).
        result = _lazy("report").finish(run_ctx, value, code, env, _NOTES) if run_ctx else _jsonable(value)
        stdout_log.flush()
        stderr_log.flush()
        chan.send({"op": "done", "ok": True, "result": result})
    except Exception as exc:
        syntax = isinstance(exc, SyntaxError)
        if not syntax:
            _report_failure(run_ctx, env, initial)
        stdout_log.flush()
        stderr_log.flush()
        if isinstance(exc, ToolError):
            error = {"type": exc.kind, "message": exc.message, "hint": exc.hint}
        elif syntax:
            error = {"type": "SyntaxError", "message": "%s (line %s)" % (exc.msg, exc.lineno)}
        else:
            error = {"type": type(exc).__name__, "message": str(exc)}
        error["traceback"] = traceback.format_exc()
        chan.send({"op": "done", "ok": False, "error": error})

    # Everything the run wrote (log frames, the report, the done frame) is already sent on an unbuffered pipe. Leave now: a normal
    # exit would join threads the program may have left running and tear the interpreter down, which the host would otherwise wait for.
    try:
        sys.__stdout__.flush()
        sys.__stderr__.flush()
    except Exception:
        pass
    os._exit(0)


if __name__ == "__main__":
    main()
