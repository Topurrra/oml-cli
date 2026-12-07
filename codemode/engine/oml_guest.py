# SPDX-License-Identifier: MIT
"""oml's program API on the OmlCodeMode engine's guest (codemode/engine/sandbox_runner.py, NDJSON v1).

oml's host (src/CodeHost/Gateway.cs) hands this module to the engine as a guest helper, so the engine's runner loads it
before the program, inside the engine's own sandbox process. It asks the host for the job ($oml.job: the program, its
arguments, state and helper modules, and the source of the program library of codemode-runtime 0.5.0,
codemode/codemode_runtime/sandbox_runner.py), runs the program with that library as the 0.5.0 runner's _main did, and
hands the outcome to the host ($oml.done). Each request the library makes (call, search, describe, catalog, snippet,
step, state) is one engine call ($oml.frame) that oml's host answers: the policy, the record, the replay and the pause
stay on the host. The engine's runner then runs its own program, which is empty.

Why the library and not the engine's own guest API: programs keep everything they had (state across programs, the
variables of a failed program, notes, run(), catalog(), summarize, shape, pick, table, diff, tools.ns.tool, typed --arg
text) and every record keeps its format. The engine's runner has no such hooks yet (see CodeHost/Host.cs)."""

import builtins
import os
import sys

_engine_call = call  # the engine's call(), taken before anything can shadow it


class _Channel(object):
    """The 0.5.0 library's channel: one engine call per request, the reply as the host wrote it."""

    def __init__(self, lib):
        self._lib = lib
        self.in_step = False

    def request(self, frame):
        if self.in_step and frame.get("op") != "step_set":
            # On replay the step returns its recorded value and fn never runs, so a request made inside fn would be
            # missing from the sequence (the 0.5.0 runner's words).
            raise RuntimeError("no tool calls, search or step inside step(); do them outside and pass the values in")
        reply = _engine_call("$oml.frame", frame)
        if not isinstance(reply, dict) or not reply.get("ok"):
            raise self._lib["_tool_error"]((reply or {}).get("error") if isinstance(reply, dict) else None)
        return reply

    def send(self, frame):
        pass  # only the 0.5.0 runner's own log streams send; printed output goes through the engine's streams


# The 0.5.0 runner's _main after its handshake, compiled under the runner's file name so a failed program's traceback
# leaves out these frames as it did there.
_RUN = '''
def _oml_run(job):
    namespace = {
        "__name__": "__codemode__",
        "__builtins__": builtins,
        "tools": _Tools(),
        "call": call,
        "parallel": parallel,
        "repeat": repeat,
        "search": search,
        "describe": describe,
        "catalog": catalog,
        "step": step,
        "run": run,
        "grep": grep,
        "tail": tail,
        "head": head,
        "summarize": summarize,
        "shape": shape,
        "pick": pick,
        "table": table,
        "diff": diff,
        "state": _LazyState(job.get("state") or {}, job.get("state_lazy") or []),
        "args": _program_args(job.get("args"), job.get("args_text")),
        "project_root": str(job.get("project_root") or ""),
        "helpers": _Helpers(job.get("helpers") or {}),
        "ToolError": ToolError,
    }
    sys.modules["helpers"] = namespace["helpers"]
    _given_args.update(namespace["args"])
    _api.update(namespace)
    initial = dict(namespace)
    notes = []
    try:
        if job.get("check"):
            frame = {"op": "done", "ok": True, "result": _check(job["code"]), "result_repr": False, "state": {}}
        else:
            value = _exec_block(job["code"], namespace, "<code>", notes)
            result, was_repr = _encode_result(value)
            encoded_state, untouched_state = _encode_state(namespace.get("state"))
            frame = {
                "op": "done",
                "ok": True,
                "result": result,
                "result_repr": was_repr,
                "state": encoded_state,
                "state_untouched": untouched_state,
                "notes": (notes if result is None else []) + _arg_notes,
            }
    except BaseException as exc:
        frame = {"op": "done", "ok": False, "error": _describe_error(exc)}
        try:
            frame["vars"], frame["vars_omitted"] = _snapshot(namespace, initial, int(job.get("vars_budget") or 0))
        except Exception:
            pass
    return frame
'''


def _main():
    job = _engine_call("$oml.job", {})
    lib = {"__name__": "codemode_runner", "__builtins__": builtins}
    exec(compile(job.pop("runner"), "codemode-runner", "exec"), lib)
    lib["_channel"] = _Channel(lib)
    exec(compile(_RUN, "codemode-runner", "exec"), lib)
    sys.stdin = open(os.devnull)
    frame = lib["_oml_run"](job)
    try:
        sys.stdout.flush()
        sys.stderr.flush()
    except Exception:
        pass
    _engine_call("$oml.done", frame)


_main()
