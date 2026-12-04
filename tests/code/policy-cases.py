"""The policy table for tests/CodeHostTests: every rule shape oml writes (CodeMode.cs defaults, the approval pin,
the rules for commands that are off, observe mode, the repo's .oml/codemode.json, argument rules) and the edges where
an engine could differ (rule order within an action, fnmatch classes, line ends, non-string and nested values, list
indices, the tool's second name), each decided by the Python runtime's own policy.py, the truth.

    python policy-cases.py <codemode folder> <cases.json to write>
"""
import itertools
import json
import sys

sys.path.insert(0, sys.argv[1])
from codemode_runtime.policy import policy_from_dict  # noqa: E402

OML = {"mode": "enforce", "default": "ask", "allow": ["oml.read", "oml.write"], "ask": ["oml.gated"], "deny": []}
REPO = dict(OML, allow=OML["allow"] + ["kanzo.list_*", "kanzo.get_*", "kanzo.next_task", "kanzo.create_task", "kanzo.update_task", "kanzo.add_comment"],
            deny=["kanzo.delete_*"])


def r(path, glob):
    return {"tool": "oml.gated", "args": {path: glob}}


OFF = dict(OML, deny=[r("args.0", "lifetime"), r("args.0", "lt"), r("args", '[[]"check",*"--team"*'), r("args", '[[]"architecture",*"--team"*'),
                      r("args.0", "server"), r("args", '[[]"review",*"--server"*'), r("args.0", "publish")])
POLICIES = {
    "oml default": OML,
    "repo .oml/codemode.json": REPO,
    "commands off (DenyTurnedOff)": OFF,
    "pin: default allow lowered to ask": dict(OML, default="ask"),
    "observe mode": dict(OML, mode="observe"),
    "observe mode with commands off": dict(OFF, mode="observe"),
    "ask beats allow": dict(OML, allow=["oml.*"], ask=["oml.gated"]),
    "case matters": dict(OML, allow=["OML.read"], ask=[]),
    "user arg ask": dict(OML, ask=["oml.gated", {"tool": "oml.write", "args": {"args.0": "apply"}}]),
    "user arg allow top-level key": dict(OML, allow=[{"tool": "kanzo.update_task", "args": {"status": "do*"}}], ask=[]),
    "default deny": dict(OML, default="deny"),
    "default allow": dict(OML, default="allow"),
    "two allow rules match (exact listed after a glob)": dict(OML, allow=["kanzo.list_*", "kanzo.list_tasks"]),
    "two deny rules match (plain listed before an argument rule)": dict(OML, deny=["oml.gated", r("args.0", "publish")]),
    "two ask rules match (glob, prefix, exact)": dict(OML, ask=["*.ge?_task", "kanzo.*", "kanzo.get_task"]),
    "bracket class in tool glob": dict(OML, allow=["kanzo.[lg]*"]),
    "negated class": dict(OML, deny=["kanzo.[!lg]*"]),
    "arg glob over a newline": dict(OML, deny=[r("args.0", "pub*")]),
    "top-level arg glob over a newline": dict(OML, deny=[{"tool": "kanzo.update_task", "args": {"status": "do*"}}]),
    "non-string arg value": dict(OML, deny=[{"tool": "kanzo.get_task", "args": {"id": "1"}}, {"tool": "kanzo.update_task", "args": {"meta": '{"a":1,"b":2}'}}]),
    "nested and indexed arg paths": dict(OML, deny=[{"tool": "kanzo.update_task", "args": {"meta.a": "1"}}, r("args.-1", "--team"),
                                                    {"tool": "kanzo.update_task", "args": {"tags.1": "x*"}}]),
    "values as JSON text": dict(OML, deny=[{"tool": "kanzo.update_task", "args": {"flag": "true"}}, {"tool": "kanzo.update_task", "args": {"none": "null"}},
                                           {"tool": "kanzo.update_task", "args": {"ratio": "0.5"}}, {"tool": "kanzo.update_task", "args": {"tags": '["*"x"*'}},
                                           {"tool": "kanzo.update_task", "args": {"title": "caf?"}}, {"tool": "kanzo.update_task", "args": {"meta": '*\\u00e9*'}}]),
    "two argument patterns on one rule": dict(OML, deny=[{"tool": "kanzo.update_task", "args": {"id": "2", "status": "do*"}}]),
}
CALLS = [
    ("oml.read", {"args": ["header", "M.oml"]}, None),
    ("oml.write", {"args": ["apply", "M.oml", "s.json"]}, None),
    ("oml.write", {"args": ["new", "W.oml"]}, None),
    ("oml.gated", {"args": ["references", "--help"]}, None),
    ("oml.gated", {"args": ["lifetime", "deploy", "M"]}, None),
    ("oml.gated", {"args": ["lt", "x"]}, None),
    ("oml.gated", {"args": ["check", "M.oml", "--team"]}, None),
    ("oml.gated", {"args": ["architecture", "--team", "x"]}, None),
    ("oml.gated", {"args": ["review", "M.oml", "--server"]}, None),
    ("oml.gated", {"args": ["publish", "M.oml"]}, None),
    ("oml.gated", {"args": ["pub\nlish", "M.oml"]}, None),
    ("oml.gated", {"args": ["check", "café", "--team"]}, None),
    ("oml.gated", {}, None),
    ("oml.nope", {}, None),
    ("kanzo.list_tasks", {"status": "doing"}, None),
    ("kanzo.get_task", {"id": 1}, None),
    ("kanzo.delete_task", {"id": 1}, None),
    ("kanzo.update_task", {"id": 1, "status": "done"}, None),
    ("kanzo.update_task", {"id": 1, "status": "todo"}, None),
    ("kanzo.other", {}, None),
    ("kanzo.update_task", {"id": 2, "status": "do\nne"}, None),
    ("kanzo.update_task", {"id": 3, "meta": {"b": 2, "a": 1}}, None),
    ("kanzo.update_task", {"id": 4, "meta": {"a": 1}, "tags": ["a", "xy"], "flag": True, "none": None, "ratio": 0.5}, None),
    ("kanzo.update_task", {"id": 5, "title": "café", "meta": "café", "tags": ['"x"']}, None),
    ("kanzo.update_task", {"id": 6, "meta": {"z": "café"}}, None),
    ("kanzo.update_task", {"id": 2, "status": "doing"}, None),
    ("kanzo.Get_Task", {"id": 1}, "kanzo.get_task"),
    ("kanzo.list_tasks_v2", {}, "kanzo.list_tasks"),
    ("oml.Gated", {"args": ["publish", "M.oml"]}, "oml.gated"),
]
cases = []
for (pname, pol), (path, args, alias) in itertools.product(POLICIES.items(), CALLS):
    d = policy_from_dict(pol).decide(path, args, alias)
    cases.append({"policy_name": pname, "policy": pol, "path": path, "args": args, "alias": alias,
                  "python": {"action": d.action, "rule": d.rule, "effective": d.effective}})
with open(sys.argv[2], "w", encoding="utf-8") as f:
    json.dump(cases, f, ensure_ascii=True, indent=1)
print(len(cases), "cases")
