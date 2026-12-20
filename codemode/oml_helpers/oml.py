# SPDX-License-Identifier: MIT
"""oml commands from a program, with the output already parsed: oml = helpers.oml; oml.read("inspect", "A.oml").

These run in the sandbox like the program itself: every call goes through the policy and the log."""

import json
import re


def J(value):
    """JSON text as a Python value; anything else (a dict, a list, plain text) as it is."""
    if isinstance(value, str):
        try:
            return json.loads(value)
        except ValueError:
            return value
    return value


def out(result, tool=None):
    """The parsed output of one oml tool result {exit, output, stderr}. Raises ToolError when the command failed."""
    result = J(result)
    if not isinstance(result, dict) or "exit" not in result:
        return result
    value = J(result.get("output"))
    if result["exit"] != 0 and (not isinstance(value, dict) or "error" in value):
        error = value.get("error") if isinstance(value, dict) else value
        hint = value.get("hint", "") if isinstance(value, dict) else ""
        message = str(error or result.get("stderr") or "no output")  # whole: a cut message hides the answer
        # A typed failure (oml doc read: unsupported, encrypted, ...) keeps its code, so a program can tell the cases apart.
        if isinstance(value, dict) and isinstance(value.get("code"), str):
            message += " [code: %s]" % value["code"]
        # The message is oml's own text, nothing before it: programs often keep only the first ~100 characters of
        # str(e), and oml's messages put the answer first. The exit code is e.exit.
        error = ToolError("OmlFailed", message, str(hint))
        error.exit = result["exit"]
        if tool in TOOLS:
            error.tool = "oml." + tool
        raise error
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
    return out(tools.oml.read(args=_line(args)), "read")


def write(*args):
    """A command that writes a new file: new, apply, migrate, memory add. write("new", ...) or write([...]).
    Returns its parsed output."""
    return out(tools.oml.write(args=_line(args)), "write")


def gated(*args):
    """install, publish, references, pull: pauses the program until the user approves.
    gated("publish", ...) or gated([...])."""
    return out(tools.oml.gated(args=_line(args)), "gated")


TOOLS = ("read", "write", "gated")


def _entry(call):
    """One entry of many() as (tool, command line). The tool may be given, ("read", ["inspect", "A.oml"]), or left out:
    ("map", ["uses", "X"]), ["map", "uses", "X"] or "map uses X". Then it is None: many() finds it."""
    if isinstance(call, str):
        return None, call.split()
    call = list(call)
    if len(call) == 2 and call[0] in TOOLS:
        return call[0], call[1].split() if isinstance(call[1], str) else _line((call[1],))
    if len(call) == 2 and isinstance(call[1], (list, tuple)):
        return None, [str(call[0])] + [str(a) for a in call[1]]
    return None, [str(a) for a in call]


def many(calls):
    """Independent commands in parallel: many([("read", ["inspect", "A.oml"]), ("write", ["new", ...])]).
    The tool may be left out (("map", ["uses", "X"]) or ["map", "uses", "X"]): the command then runs with the tool oml
    names for it (read first; a write or gated command is sent again to its own tool, so gated still asks the user).
    Returns their parsed outputs in order; the first failure raises."""
    planned = [_entry(c) for c in calls]
    results = parallel([("oml." + (tool or "read"), {"args": args}) for tool, args in planned], on_error="return")
    outputs = []
    for (tool, args), result in zip(planned, results):
        if tool is None:
            # oml answers a command sent to the wrong tool with exit 2 and "'new' runs with the write tool, not read".
            value = result if isinstance(result, ToolError) else J(result)
            text = str(value) if not isinstance(value, dict) else str(value.get("output")) + str(value.get("stderr") or "")
            right = re.search(r"runs with the (write|gated) tool", text)
            if right:
                tool = right.group(1)
                result = getattr(tools.oml, tool)(args=args)
        if isinstance(result, ToolError):
            raise result
        outputs.append(out(result, tool or "read"))
    return outputs
