# SPDX-License-Identifier: MIT
"""oml's program surface on the OmlCodeMode engine's guest (codemode/engine/sandbox_runner.py, NDJSON v1).

oml's host (src/CodeHost/Gateway.cs) hands this module to the engine as the guest helper "_oml". The engine's runner
loads it, then runs one line, helpers._oml.main(), and main() runs the real program in the namespace oml programs have
always had.

From the engine (its guest API, unchanged): the transport of tool calls (call for one, call_batch for parallel: a batch is
one host round trip with one outcome per call), repeat, grep, head, tail, summarize, shape, pick, table, diff, the program's args
(numbers given with --arg remember their text: the engine's ArgInt/ArgFloat and their notes), ToolError, and oml's
helper modules (helpers.oml), which the engine loads like this one.

Kept here, because the engine's own guest does it differently and oml's records, replay and answers depend on it:
  - How a program runs: a top-level return anywhere, the value of a trailing if/with/try, the note for a value lost at
    the end of a block, SystemExit as an outcome, every name a program assigns (the engine returns a variable named
    `result` instead of the last expression and needs its return at the top level).
  - state (the session dict across programs, large keys fetched on first read), step (one recorded step, no calls
    inside), search, describe, catalog and run(snippet): requests in oml's record format, answered by oml's host
    through the reserved call "$oml.req" exactly as before, so a record replays and verifies on either host.
  - tools.ns.tool(...), the helpers object (helpers.<name>, from helpers import name), project_root.
  - The outcome: the result (a value JSON cannot hold comes back as its repr, flagged), state, notes, the program's
    variables when it fails, the error with oml's hints and a traceback of the program's own frames. It goes to the
    host in one reserved call, "$oml.out"; the engine's own result is then None."""

import ast
import builtins
import json
import linecache
import os
import re
import sys
import traceback
import types

_E = {}  # the engine's guest API of this run (set by main)
_S = {"in_step": False}


def _jsonable(value, what):
    """Round-trip through JSON so the program holds exactly what the host recorded."""
    try:
        return json.loads(json.dumps(value, allow_nan=False))
    except (TypeError, ValueError) as exc:
        raise TypeError("%s must be JSON-serializable: %s" % (what, exc))


def _tool_error(error):
    error = error or {}
    return _E["ToolError"](error.get("type", "ToolError"), error.get("message", ""), error.get("hint", ""))


def _request(frame):
    """One request in oml's record format, answered by oml's host (Gateway.Dispatch)."""
    if _S["in_step"] and frame.get("op") != "step_set":
        # On replay the step returns its recorded value and fn never runs, so a request made inside fn would be
        # missing from the sequence.
        raise RuntimeError("no tool calls, search or step inside step(); do them outside and pass the values in")
    reply = _E["call"]("$oml.req", frame)
    if not isinstance(reply, dict) or not reply.get("ok"):
        raise _tool_error(reply.get("error") if isinstance(reply, dict) else None)
    return reply


# -- tool calls -----------------------------------------------------------------------------------------------------


def parallel(calls, return_errors=False, on_error=None):
    """Run independent tool calls at the same time: a list of ("namespace.tool", {arguments}) pairs, results in order.
    on_error="return" gives a failed call's ToolError in the list instead of raising (return_errors=True is the older
    spelling)."""
    if on_error is not None:
        if on_error not in ("raise", "return"):
            raise ValueError("on_error must be 'raise' or 'return', not %r" % (on_error,))
        if return_errors and on_error == "raise":
            raise ValueError("return_errors=True and on_error='raise' contradict each other; give on_error alone")
        return_errors = on_error == "return"
    batch = []
    for entry in calls:
        if isinstance(entry, str):
            path, args = entry, {}
        else:
            entry = tuple(entry)
            if len(entry) == 1:
                path, args = entry[0], {}
            elif len(entry) == 2:
                path, args = entry
            else:
                raise TypeError("parallel() takes (path, arguments) pairs")
        if not isinstance(path, str):
            raise TypeError("a tool path must be a string like 'namespace.tool'")
        if args is None:
            args = {}
        if not isinstance(args, dict):
            raise TypeError("arguments of %s must be a dict" % path)
        batch.append((path, _jsonable(args, "arguments of %s" % path)))
    if not batch:
        return []
    if _S["in_step"]:
        raise RuntimeError("no tool calls, search or step inside step(); do them outside and pass the values in")
    out = []
    for index, value in enumerate(_E["call_batch"](batch, on_error="return")):
        if isinstance(value, _E["ToolError"]):
            value.tool = batch[index][0]
            if not return_errors:
                raise value
        out.append(value)
    return out


def call(path, args=None, on_error="raise", **kwargs):
    """Call one tool by path: call("demo.read_note", {"id": 1}). on_error="return" gives a failed call's ToolError back
    as the value instead of raising it."""
    if on_error not in ("raise", "return"):
        raise ValueError("on_error must be 'raise' or 'return', not %r" % (on_error,))
    merged = dict(args or {})
    merged.update(kwargs)
    if not isinstance(path, str):
        raise TypeError("a tool path must be a string like 'namespace.tool'")
    if _S["in_step"]:
        raise RuntimeError("no tool calls, search or step inside step(); do them outside and pass the values in")
    # The engine's own single call: its error carries the kind once (it did twice before codemode 883bc65).
    try:
        result = _E["call"](path, _jsonable(merged, "arguments of %s" % path), on_error=on_error)
    except _E["ToolError"] as exc:
        exc.tool = path
        raise
    if isinstance(result, _E["ToolError"]):
        result.tool = path
    return result


class _Tool(object):
    __slots__ = ("_path",)

    def __init__(self, path):
        self._path = path

    def __call__(self, *args, **kwargs):
        if args:
            if len(args) == 1 and isinstance(args[0], dict) and not kwargs:
                return call(self._path, args[0])
            raise TypeError("%s takes keyword arguments; see describe(%r)" % (self._path, self._path))
        return call(self._path, kwargs)

    def __repr__(self):
        return "<tool %s>" % self._path


class _Namespace(object):
    """tools.demo: any attribute is a tool; whether it exists is the host's call, recorded like any other outcome."""

    __slots__ = ("_name",)

    def __init__(self, name):
        self._name = name

    def __getattr__(self, tool):
        if tool.startswith("_"):
            raise AttributeError(tool)
        return _Tool("%s.%s" % (self._name, tool))

    def __repr__(self):
        return "<namespace %s; use describe(%r)>" % (self._name, self._name)


class _Tools(object):
    def __getattr__(self, name):
        if name.startswith("_"):
            raise AttributeError(name)
        return _Namespace(name)

    def __repr__(self):
        return "<tools; use search('words') to find one>"


# -- discovery ------------------------------------------------------------------------------------------------------


class _Listing(list):
    """A list that knows how much it left out: total is the full count, more is how many are not in the list."""

    total = 0
    more = 0


class _Info(dict):
    """What describe() returns: a dict that prints as short text."""

    def __str__(self):
        return _info_text(self)

    def __getitem__(self, key):
        if isinstance(key, slice):
            raise TypeError(
                "describe() returns a dict (keys: %s), not text; use str(...) for a short text, or a key such as "
                "['signature']" % ", ".join(sorted(self))
            )
        return dict.__getitem__(self, key)


def _info_text(info):
    kind = info.get("kind")
    if kind == "tool":
        lines = [str(info.get("signature", info.get("path", "")))]
        if info.get("description"):
            lines.append("  " + " ".join(str(info["description"]).split()))
        if isinstance(info.get("params"), dict) and info["params"]:
            for pname, pdesc in info["params"].items():
                lines.append("  param %s: %s" % (pname, pdesc))
        policy = str(info.get("policy", ""))
        if info.get("policyDependsOnArguments"):
            policy += " (some rules depend on the arguments)"
        lines.append("  policy: " + policy)
        if "lastResultShape" in info:
            lines.append("  lastResultShape: " + json.dumps(info["lastResultShape"], separators=(",", ":")))
        elif "outputSchema" not in info:
            lines.append("  result: no schema published; look at one result with shape(value)")
        return "\n".join(lines)
    if kind == "namespace":
        lines = ["%s: %s tools" % (info.get("namespace"), info.get("toolCount"))]
        lines += ["  " + str(sig) for sig in info.get("tools", [])]
        if info.get("toolsNotShown"):
            lines.append("  ... and %s more; use search('words')" % info["toolsNotShown"])
        return "\n".join(lines)
    return json.dumps(dict(info), indent=1, sort_keys=True)


def search(query="", limit=None, namespace=None, describe=False):
    """Find tools, snippets and helpers: one-line entries; .total is every match, .more what was left out.
    namespace keeps the search to one server's tools; describe=True adds compact parameter descriptions."""
    frame = {"op": "search", "query": str(query)}
    if limit is not None:
        frame["limit"] = int(limit)
    if namespace is not None:
        frame["namespace"] = str(namespace)
    if describe:
        frame["describe"] = True
    value = _request(frame)["value"]
    if isinstance(value, dict):
        hits = _Listing(value.get("hits") or [])
        hits.total = int(value.get("total", len(hits)))
    else:  # the shape recorded by an older runtime
        hits = _Listing(value or [])
        hits.total = len(hits)
    hits.more = max(0, hits.total - len(hits))
    if hits.more:
        print("search(%r): showing %d of %d matches; pass limit=%d for all of them, or narrow the query."
              % (str(query), len(hits), hits.total, hits.total))
    return hits


def describe(target, compact=None):
    """Detail for "namespace.tool", a namespace, "snippet:name", or a list of targets: a dict whose str() is short
    text. compact=True (the default for a list) gives parameter stubs instead of the JSON schema."""
    if isinstance(target, (list, tuple)):
        targets = [str(item) for item in target]
        use_compact = True if compact is None else bool(compact)
        raw = _request({"op": "describe", "targets": targets, "compact": use_compact})["value"]
        out = {}
        if isinstance(raw, dict):
            for k, v in raw.items():
                out[k] = _Info(v) if isinstance(v, dict) else v
        return out
    frame = {"op": "describe", "target": str(target)}
    if compact:
        frame["compact"] = True
    return _Info(_request(frame)["value"])


def catalog(namespace=None):
    """Compact metadata for all tools (or one namespace), to filter in Python."""
    frame = {"op": "catalog"}
    if namespace is not None:
        frame["namespace"] = str(namespace)
    return _request(frame)["value"]


def step(name, fn):
    """Record the value of fn() under name: on a resumed pass the program runs again from the top and step returns the
    recorded value instead of calling fn. Use it for the time, a random choice, a file listing."""
    if not callable(fn):
        raise TypeError("step(name, fn): fn must be callable")
    reply = _request({"op": "step", "name": str(name)})
    if reply.get("hit"):
        return reply.get("value")
    _S["in_step"] = True
    try:
        value = _jsonable(fn(), "the value of step %r" % (name,))
    except Exception as exc:
        # Recorded as a failure so that a replayed pass fails the same way.
        message = "%s: %s" % (type(exc).__name__, exc)
        _request({"op": "step_set", "seq": reply["seq"], "error": {"type": "StepError", "message": message}})
        raise _E["ToolError"]("StepError", message)
    finally:
        _S["in_step"] = False
    _request({"op": "step_set", "seq": reply["seq"], "value": value})
    return value


def run(name, **args):
    """Run a saved snippet; it reads its arguments from args."""
    reply = _request({"op": "snippet", "name": str(name)})
    namespace = dict(_E["api"])
    namespace["args"] = _jsonable(args, "snippet arguments")
    for key, value in args.items():
        if hasattr(type(value), "_arg_init"):  # a number from --arg keeps its text
            namespace["args"][key] = value
    return _exec_block(reply["value"]["code"], namespace, "<snippet:%s>" % name)


class _LazyState(dict):
    """The session's state dict: keys over 8 KB stay on the host until the program reads them."""

    def __init__(self, initial, lazy_keys):
        dict.__init__(self, initial or {})
        self._lazy = set(lazy_keys or ())

    def _fetch(self, key):
        if key in self._lazy:
            self._lazy.remove(key)
            val = _request({"op": "state_get", "key": str(key)})["value"]
            dict.__setitem__(self, key, val)
            return val
        raise KeyError(key)

    def _materialize_all(self):
        for k in sorted(self._lazy):
            self._fetch(k)

    def __contains__(self, key):
        return dict.__contains__(self, key) or key in self._lazy

    def __len__(self):
        return dict.__len__(self) + len(self._lazy)

    def __iter__(self):
        for k in dict.__iter__(self):
            yield k
        for k in sorted(self._lazy):
            yield k

    def __getitem__(self, key):
        if dict.__contains__(self, key):
            return dict.__getitem__(self, key)
        return self._fetch(key)

    def get(self, key, default=None):
        if dict.__contains__(self, key):
            return dict.__getitem__(self, key)
        if key in self._lazy:
            return self._fetch(key)
        return default

    def __setitem__(self, key, value):
        self._lazy.discard(key)
        dict.__setitem__(self, key, value)

    def __delitem__(self, key):
        if key in self._lazy:
            self._lazy.remove(key)
            return
        dict.__delitem__(self, key)

    def pop(self, key, *args):
        if key in self._lazy:
            val = self._fetch(key)
            dict.__delitem__(self, key)
            return val
        return dict.pop(self, key, *args)

    def setdefault(self, key, default=None):
        if key in self._lazy:
            return self._fetch(key)
        return dict.setdefault(self, key, default)

    def update(self, *args, **kwargs):
        other = dict(*args, **kwargs)
        for k in other:
            self._lazy.discard(k)
        dict.update(self, other)

    def clear(self):
        self._lazy.clear()
        dict.clear(self)

    def keys(self):
        return list(dict.keys(self)) + sorted(self._lazy)

    def values(self):
        self._materialize_all()
        return dict.values(self)

    def items(self):
        self._materialize_all()
        return dict.items(self)

    def copy(self):
        self._materialize_all()
        return dict.copy(self)

    def __eq__(self, other):
        self._materialize_all()
        return dict.__eq__(self, other)

    def __repr__(self):
        self._materialize_all()
        return dict.__repr__(self)


class _Helpers(object):
    """helpers.<module>.<function>(): the project's own functions (the engine loads the modules)."""

    def __init__(self, modules):
        self._modules = modules

    def __getattr__(self, name):
        if name.startswith("_"):
            raise AttributeError(name)
        if name not in self._modules:
            raise AttributeError(
                "no helper module %r; this project has: %s" % (name, ", ".join(sorted(self._modules)) or "none")
            )
        return self._modules[name]

    def __dir__(self):
        return sorted(self._modules)

    def __repr__(self):
        return "<helpers: %s>" % (", ".join(sorted(self._modules)) or "none")


# -- running the program --------------------------------------------------------------------------------------------
# The result of a program is the value of its last expression: at the top level, or at the end of the branch of a
# trailing if, with or try that ran. A top-level return VALUE ends the program with that value. Python refuses return
# outside a function, so the tree is rewritten before it is compiled: the return becomes a raise of _Return, and the
# last expression of each branch an assignment to a private name.

_RETURN_NAME = "__codemode_return"  # names start with _: never among the kept variables
_VALUE_NAME = "__codemode_value"
_VALUE_BLOCKS = (ast.If, ast.With, ast.Try) + ((ast.TryStar,) if hasattr(ast, "TryStar") else ())
_LOOPS = (ast.For, ast.While)


class _Return(BaseException):
    """A top-level return. Not an Exception, so that except Exception in the program does not stop it."""

    def __init__(self, value=None):
        BaseException.__init__(self)
        self.value = value


class _TopLevelReturns(ast.NodeTransformer):
    """return X in top-level code becomes raise __codemode_return(X); a function, lambda or class keeps its own."""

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
    """The blocks of a trailing if, with or try whose value is the result: the one that ran last."""
    if isinstance(node, ast.If):
        return [node.body, node.orelse] if node.orelse else [node.body]
    if isinstance(node, ast.With):
        return [node.body]
    handlers = [handler.body for handler in node.handlers]
    return [node.orelse] + handlers if node.orelse else [node.body] + handlers


def _keep_branch_values(node):
    for block in _branches(node):
        last = block[-1]
        if isinstance(last, ast.Expr):
            store = ast.Assign(targets=[ast.Name(id=_VALUE_NAME, ctx=ast.Store())], value=last.value)
            block[-1] = ast.copy_location(store, last)
        elif isinstance(last, _VALUE_BLOCKS):
            _keep_branch_values(last)
        else:  # a branch that ends in something else gives null
            store = ast.Assign(targets=[ast.Name(id=_VALUE_NAME, ctx=ast.Store())], value=ast.Constant(value=None))
            block.append(ast.copy_location(store, last))


def _rewrite(tree):
    _TopLevelReturns().visit(tree)
    last = None
    if tree.body and isinstance(tree.body[-1], ast.Expr):
        last = tree.body.pop()
    elif tree.body and isinstance(tree.body[-1], _VALUE_BLOCKS):
        _keep_branch_values(tree.body[-1])
    ast.fix_missing_locations(tree)
    return last


def _ends_in_value(block):
    # A call is there for its effect (print, a tool call); a name, a dict or a sum is there to be the result.
    return bool(block) and isinstance(block[-1], ast.Expr) and not isinstance(block[-1].value, ast.Call)


def _lost_in(node):
    if isinstance(node, _LOOPS):
        return _ends_in_value(node.body) or _ends_in_value(node.orelse)
    if not isinstance(node, _VALUE_BLOCKS):
        return False
    kept = _branches(node)
    blocks = [node.body, getattr(node, "orelse", None) or [], getattr(node, "finalbody", None) or []]
    blocks += [handler.body for handler in getattr(node, "handlers", None) or []]
    if any(_ends_in_value(block) for block in blocks if not any(block is other for other in kept)):
        return True
    return any(block and _lost_in(block[-1]) for block in kept)


def _exec_block(code, namespace, filename, notes=None):
    linecache.cache[filename] = (len(code), None, code.splitlines(True), filename)
    tree = ast.parse(code, filename, "exec")
    if notes is not None and tree.body and _lost_in(tree.body[-1]):
        notes.append(
            "The result is null: the program ends with a block whose value is not the result. A value at the end "
            "of a loop (for, while), of a finally block, or of a try body that has an else, does not count. Assign "
            "it to a name and end the program with that name on its own line, or write return VALUE."
        )
    last = _rewrite(tree)
    namespace[_RETURN_NAME] = _Return
    namespace[_VALUE_NAME] = None
    try:
        exec(compile(tree, filename, "exec"), namespace)
        if last is not None:
            return eval(compile(ast.Expression(last.value), filename, "eval"), namespace)
        return namespace.get(_VALUE_NAME)
    except _Return as done:
        return done.value


# -- the outcome ----------------------------------------------------------------------------------------------------


def _result_default(value):
    if isinstance(value, (set, frozenset)):
        try:
            return sorted(value)
        except TypeError:
            return list(value)
    raise TypeError("not JSON-serializable")


def _encode_result(value):
    """(json value, was_repr): a value JSON cannot hold comes back as its repr, flagged."""
    try:
        return json.loads(json.dumps(value, default=_result_default, allow_nan=False)), False
    except (TypeError, ValueError):
        return repr(value), True


def _encode_state(state):
    if not isinstance(state, dict):
        raise TypeError("state must be a dict, not %s" % type(state).__name__)
    out = {}
    untouched = []
    if isinstance(state, _LazyState):
        untouched = sorted(state._lazy)
        items = dict.items(state)
    else:
        items = state.items()
    for key, value in items:
        if not isinstance(key, str):
            raise TypeError("state keys must be strings, got %r" % (key,))
        out[key] = _jsonable(value, "state[%r]" % key)
    return out, untouched


def _snapshot(namespace, initial, budget):
    """The top-level variables of a program that failed, as JSON, smallest first up to budget characters."""
    encoded = {}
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
            continue
    kept = {}
    omitted = []
    used = 0
    for name in sorted(encoded, key=lambda key: (len(encoded[key]), key)):
        size = len(encoded[name])
        if used + size > budget:
            omitted.append({"name": name, "chars": size})
            continue
        used += size
        kept[name] = json.loads(encoded[name])
    return kept, omitted


_SHELL_HINT = (
    "If this program went through a shell (a heredoc, -c, echo), the shell may have changed its backslashes: "
    "\\n in a string becomes a real line break. Write the program to a file with your file tool and run it "
    "with -f, or pass it to the execute tool, where no shell is involved."
)
_SYNTAX_HINTS = (
    ("'return' outside function", "In a class body or a helper module, Python allows return only inside a function: "
                                  "move it into one. In the program itself, return VALUE at the top level ends the "
                                  "program with that value, and so does ending it with an expression."),
    ("'await' outside", "Calls are synchronous here: remove 'await'. Use parallel([...]) to run calls at the same time."),
    ("unterminated string literal", _SHELL_HINT),
    ("EOL while scanning string literal", _SHELL_HINT),
    ("unexpected character after line continuation", _SHELL_HINT),
    ("(unicode error)", "A backslash in a string started an escape such as \\U or \\x. Use forward slashes in "
                        "paths, or a raw string: r'C:\\Users\\name'."),
)
_SHAPE_HINT = (
    "The value is not shaped the way the program assumed. Look before indexing: shape(value) shows keys and "
    "types, and describe('namespace.tool') shows a tool's result schema when the server publishes one."
)
_UNCAUGHT_HINT = (
    "A failed call raised ToolError and ended the program. Wrap calls that may fail in try/except ToolError, "
    "or use call(path, args, on_error='return'), so the rest of the work is kept."
)
_SHAPE_ERRORS = ("string indices must be", "is not subscriptable", "'NoneType' object", "has no attribute",
                 "list indices must be", "object is not iterable")
_NOT_TEXT = re.compile(r"the JSON object must be str, bytes or bytearray, not (\w+)")
# Frames of oml's helper and of the engine's runner are not the program's: a traceback leaves them out.
_HIDDEN = ("<helper:_oml>", "<pure>", "<cpy>", "<report>", "<catalog>", "<argtext>")


def _json_twice_hint(message, given):
    """json.loads(args["x"]) on a value that --arg already read as JSON: say so."""
    found = _NOT_TEXT.search(message)
    if not found or not isinstance(given, dict):
        return ""
    kind = found.group(1)
    names = sorted(name for name, value in given.items() if not isinstance(value, str) and type(value).__name__ == kind)
    if not names:
        return ""
    return (
        "args[%r] is already read: a value given with --arg that is valid JSON arrives as the value (a list, an "
        "object, a number), not as text. Use it as it is, or pass --arg-text %s=... to get the text." % (names[0], names[0])
    )


def _relative_path_hint(exc):
    name = getattr(exc, "filename", None)
    if not isinstance(name, str) or not name or os.path.isabs(name) or name.startswith("<"):
        return ""
    shown = name.replace("\\", "/")
    if shown.startswith("./"):
        shown = shown[2:]
    return (
        "A program runs in an empty folder of its own, so a relative path does not reach the project's files. "
        "The project's folder is project_root: open(project_root + '/%s')." % shown
    )


def _hidden(filename):
    return filename in _HIDDEN or filename.endswith(("sandbox_runner.py", "sandbox_runner_lib.py"))


def _describe_error(exc, given):
    kind = type(exc).__name__
    message = str(exc)
    hint = ""
    if isinstance(exc, SyntaxError):
        message = "%s (line %s)" % (exc.msg, exc.lineno)
        for needle, text in _SYNTAX_HINTS:
            if needle in (exc.msg or ""):
                hint = text
    elif isinstance(exc, SystemExit):
        hint = "Do not call exit(); end the program with an expression, or with return VALUE."
    elif isinstance(exc, _E["ToolError"]):
        kind = exc.kind
        message = exc.message
        hint = " ".join(part for part in (exc.hint, _UNCAUGHT_HINT) if part)
    elif isinstance(exc, (KeyError, IndexError)):
        hint = _SHAPE_HINT
    elif isinstance(exc, (TypeError, AttributeError)) and any(needle in message for needle in _SHAPE_ERRORS):
        hint = _SHAPE_HINT
    elif isinstance(exc, (FileNotFoundError, NotADirectoryError)):
        hint = _relative_path_hint(exc)
    if isinstance(exc, TypeError) and _json_twice_hint(message, given):
        hint = _json_twice_hint(message, given)
    frames = [f for f in traceback.extract_tb(exc.__traceback__) if not _hidden(f.filename)]
    if isinstance(exc, SyntaxError) and str(exc.filename or "").startswith("<"):
        frames = []  # the program itself did not parse: the exception line already shows the place
    if any(f.filename.startswith("<helper:") and f.filename not in linecache.cache for f in frames):
        # A helper module's lines, for the traceback (the engine compiled it; the host has its source).
        try:
            for name, source in (_E["call"]("$oml.sources", {}) or {}).items():
                filename = "<helper:%s>" % name
                linecache.cache[filename] = (len(source), None, source.splitlines(True), filename)
            frames = [f for f in traceback.extract_tb(exc.__traceback__) if not _hidden(f.filename)]
        except Exception:
            pass
    lines = ["Traceback (most recent call last):\n"] if frames else []
    lines += traceback.format_list(frames) + traceback.format_exception_only(type(exc), exc)
    error = {"type": kind, "message": message, "traceback": "".join(lines)}
    if isinstance(exc, _E["ToolError"]) and getattr(exc, "tool", None) in ("oml.read", "oml.write", "oml.gated"):
        error["tool"] = exc.tool
    if hint:
        error["hint"] = hint
    return error


# -- the run ----------------------------------------------------------------------------------------------------------

# The engine's names a program sees as they are (each yields to nothing: oml's namespace is fixed).
_FROM_ENGINE = ("repeat", "grep", "tail", "head", "summarize", "shape", "pick", "table", "diff", "ToolError")


def main():
    env = sys._getframe(1).f_globals  # the program namespace the engine's runner made
    for name in ("call", "call_batch") + _FROM_ENGINE:
        _E[name] = env[name]
    job = _E["call"]("$oml.job", {})
    engine_helpers = env.get("helpers")
    modules = dict((name, module) for name, module in vars(engine_helpers).items()
                   if not name.startswith("_")) if engine_helpers is not None else {}
    given = env.get("args") if isinstance(env.get("args"), dict) else {}
    namespace = {
        "__name__": "__codemode__",
        "__builtins__": builtins,
        "tools": _Tools(),
        "call": call,
        "parallel": parallel,
        "search": search,
        "describe": describe,
        "catalog": catalog,
        "step": step,
        "run": run,
        "state": _LazyState(job.get("state") or {}, job.get("state_lazy") or []),
        "args": given,
        "project_root": str(job.get("project_root") or ""),
        "helpers": _Helpers(modules),
        "json": json,  # agents expect it in the globals, like helpers
    }
    for name in _FROM_ENGINE:
        namespace[name] = env[name]
    sys.modules["helpers"] = namespace["helpers"]  # so that "from helpers import name" works
    _E["api"] = namespace
    # A helper module sees the names a program sees: the engine gave it its own API; oml's replaces that, and what the
    # module defines itself stays.
    for name, module in modules.items():
        scope = module.__dict__
        for key, value in namespace.items():
            if key in ("__name__", "__builtins__"):
                continue
            if key not in scope or scope[key] is env.get(key):
                scope[key] = value
        sys.modules["helpers." + name] = module
    initial = dict(namespace)
    notes = []
    try:
        if job.get("check"):
            compile(job["code"], "<code>", "exec")
            frame = {"ok": True, "result": None, "result_repr": False, "state": {}}
        else:
            value = _exec_block(job["code"], namespace, "<code>", notes)
            result, was_repr = _encode_result(value)
            encoded_state, untouched_state = _encode_state(namespace.get("state"))
            frame = {
                "ok": True,
                "result": result,
                "result_repr": was_repr,
                "state": encoded_state,
                "state_untouched": untouched_state,
                "notes": notes if result is None else [],
            }
    except BaseException as exc:  # SystemExit and KeyboardInterrupt are outcomes too
        frame = {"ok": False, "error": _describe_error(exc, given)}
        try:
            frame["vars"], frame["vars_omitted"] = _snapshot(namespace, initial, int(job.get("vars_budget") or 0))
        except Exception:
            pass  # the snapshot is a courtesy; the error is the outcome
    try:  # printed output reaches the host before the outcome, which the host may answer at once
        sys.stdout.flush()
        sys.stderr.flush()
    except Exception:
        pass
    _E["call"]("$oml.out", frame)
    return None
