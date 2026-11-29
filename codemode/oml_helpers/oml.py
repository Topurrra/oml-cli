# SPDX-License-Identifier: MIT
"""oml commands from a program, with the output already parsed: oml = helpers.oml; oml.read("inspect", "A.oml").

These run in the sandbox like the program itself: every call goes through the policy and the log."""

import json


def J(value):
    """JSON text as a Python value; anything else (a dict, a list, plain text) as it is."""
    if isinstance(value, str):
        try:
            return json.loads(value)
        except ValueError:
            return value
    return value


def out(result):
    """The parsed output of one oml tool result {exit, output, stderr}. Raises ToolError when the command failed."""
    result = J(result)
    if not isinstance(result, dict) or "exit" not in result:
        return result
    value = J(result.get("output"))
    if result["exit"] != 0 and (not isinstance(value, dict) or "error" in value):
        error = value.get("error") if isinstance(value, dict) else value
        hint = value.get("hint", "") if isinstance(value, dict) else ""
        message = str(error or result.get("stderr") or "no output")[:1000]
        # A typed failure (oml doc read: unsupported, encrypted, ...) keeps its code, so a program can tell the cases apart.
        if isinstance(value, dict) and isinstance(value.get("code"), str):
            message += " [code: %s]" % value["code"]
        raise ToolError("OmlFailed", "oml exited %s: %s" % (result["exit"], message), str(hint))
    return value


def _line(args):
    """The command line as a list of strings, from separate arguments (read("inspect", path)) or from one list or tuple
    (read(["inspect", path])); both forms work."""
    if len(args) == 1 and isinstance(args[0], (list, tuple)):
        args = args[0]
    return [str(a) for a in args]


def read(*args):
    """A command that only reads: read("inspect", "A.oml", "--own") or read(["inspect", "A.oml", "--own"]).
    Returns its parsed output."""
    return out(tools.oml.read(args=_line(args)))


def write(*args):
    """A command that writes a new file: new, apply, migrate, memory add. write("new", ...) or write([...]).
    Returns its parsed output."""
    return out(tools.oml.write(args=_line(args)))


def gated(*args):
    """install, publish, references, pull, lifetime, server: pauses the program until the user approves.
    gated("publish", ...) or gated([...])."""
    return out(tools.oml.gated(args=_line(args)))


def many(calls):
    """Independent commands in parallel: many([("read", ["inspect", "A.oml"]), ("write", ["new", ...])]).
    Returns their parsed outputs in order."""
    results = parallel([("oml." + tool, {"args": _line((args,))}) for tool, args in calls])
    return [out(r) for r in results]
