#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""oml's entry point to the code-mode runtime. `oml code <command>` starts it as

    python -I <oml>/codemode/oml_code.py --config <project>/.oml/codemode/config.json --home <project>/.oml/codemode <command> ...

and passes stdin, stdout, stderr and the exit code through. Nothing here changes how the runtime decides, runs or
records a call. Most of what is oml's goes through the runtime's own settings:

- hints print `oml code ...` (the full path of the oml.exe that started it): CODEMODE_COMMAND, set below;
- programs go in `.oml/code/`: `work_dir` in the config oml writes;
- `oml code init` writes `.oml/codemode.json`: init's `out` and `work_dir`.

Still wrapped (private names: check them after a sync of the runtime): the unwrapping of a failed oml call (its JSON
envelope is data), the tool description and the instructions (the oml section, with the server's own tool
descriptions), init (the project root, and a server called oml is left out), the terminal check's hint (a person's
settings go in .oml/codemode.json, not in the generated config), the daemon (`oml code run` goes through it unless
code.daemon is off; see _patch_daemon: it restarts when oml changed, keeps agents and secrets apart, never stops
under a program, and fails closed when a name of the runtime moved), the start of a detached worker and of the
daemon (both start from this file, so they have these patches too), and what never cuts (_patch_never_cut, which
also replaces the sandbox runner's source: the sandbox is another process).

The runtime itself (codemode_runtime/) is a copy of the author's standalone code-mode project.
"""

import hashlib
import hmac
import json
import os
import re
import sys
import threading
import time
from pathlib import Path

if sys.version_info < (3, 9):
    sys.stderr.write("oml code needs Python 3.9 or newer; this is %s\n" % sys.version.split()[0])
    sys.exit(2)

_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)  # python -I leaves the script's folder off sys.path

from codemode_runtime import cli, errors, instructions as _instructions, project, runtime  # noqa: E402
import oml_guide  # noqa: E402

OWN_CONFIG = ".oml/codemode.json"
WORK_DIR = ".oml/code"


def _patch():
    oml = os.environ.get("OML_EXE")
    if oml:
        # `oml code` passes --config and --home itself, so a hint is the oml command and the subcommand. Set in the
        # environment, so a detached worker prints the same hints.
        path = oml.replace("\\", "/")
        os.environ["CODEMODE_COMMAND"] = ('"%s"' % path if " " in path else path) + " code"

    require = cli._require_terminal

    def require_terminal(rt, what, give_user):
        try:
            require(rt, what, give_user)
        except errors.TerminalRequired as refusal:
            # oml writes the runtime's config; the person's own settings go in .oml/codemode.json.
            refusal.hint = (refusal.hint or "").replace("in the config.", "in %s." % OWN_CONFIG)
            raise

    cli._require_terminal = require_terminal

    describe = runtime.Runtime.tool_description

    def tool_description(self):
        text = describe(self)
        if "oml" in self.config.connectors:
            text += "\n\n" + oml_guide.prompt(_oml_tools(self))
        return text

    runtime.Runtime.tool_description = tool_description

    block = _instructions.instructions

    def instructions(*args, **kwargs):
        return oml_guide.instructions(block(*args, **kwargs))

    _instructions.instructions = instructions

    init = project.init

    def init_for_oml(folder, source=None, force=False, home=None, out=None, work_dir=None):
        folder = os.environ.get("OML_CODE_PROJECT") or str(folder)  # the project root, wherever oml was started
        report = init(Path(folder), source=source, force=force, home=home,
                      out=out or os.path.join(folder, OWN_CONFIG), work_dir=work_dir or WORK_DIR)
        # oml finds .oml/codemode.json and sets work_dir itself: neither needs saying in the file or the notes.
        if not work_dir:
            oml_guide.drop_key(report["config"], "work_dir")
        report["notes"] = [n for n in report.get("notes", []) if not n.startswith("The config is not where the runtime looks")]
        oml_guide.drop_own_connector(report["config"], report)
        return report

    project.init = init_for_oml

    # A call `oml mcp` refuses (a command sent to the wrong tool: {"exit": 2, "output": {"error", "useTool"}}) is marked
    # isError, which the runtime (still in 0.5.0) turns into an error whose text is cut. The program gets the whole
    # envelope as data instead, as for any other exit code. helpers.oml.out still raises when the output is an error.
    from codemode_runtime.connectors import mcp_common
    unwrap = mcp_common.unwrap_result

    def unwrap_result(result, parse_json_text=True):
        if isinstance(result, dict) and result.get("isError"):
            content = result.get("content") if isinstance(result.get("content"), list) else []
            texts = [b.get("text", "") for b in content if isinstance(b, dict) and b.get("type") == "text"]
            if len(texts) == 1:
                try:
                    value = json.loads(texts[0])
                except ValueError:
                    value = None
                if isinstance(value, dict) and "exit" in value and "output" in value:
                    return value
        return unwrap(result, parse_json_text)

    mcp_common.unwrap_result = unwrap_result

    # (The sandbox frame cap follows limits.max_value_bytes in the runtime itself since b4c0cc1, warm standbys
    # included: oml raises that limit to 64 MB, and no wrap is needed any more.)

    # A detached program (run --detach) and the daemon run in a process the runtime starts from its own __main__.py,
    # which would run without the patches here (a failed oml call would be an error there, not data). They start
    # from this file instead, with the same arguments.
    from codemode_runtime import procutil
    spawn = procutil.spawn_detached
    own_main = os.path.join(os.path.dirname(os.path.abspath(cli.__file__)), "__main__.py")

    def spawn_detached(argv, *args, **kwargs):
        argv = list(argv)
        if len(argv) > 1 and os.path.normcase(os.path.abspath(argv[1])) == os.path.normcase(own_main):
            # The same Python flags oml started this one with (-I, -X utf8).
            flags = (["-I"] if sys.flags.isolated else []) + (["-X", "utf8"] if sys.flags.utf8_mode else [])
            argv[1:2] = flags + [os.path.abspath(__file__)]
        return spawn(argv, *args, **kwargs)

    procutil.spawn_detached = spawn_detached

    _patch_never_cut()
    _patch_examples()
    _patch_daemon()


_PATCHED = set()


def _patch_examples():
    """The runtime remembers a content-free example of each tool's last arguments (lastArgsExample in describe() and
    search(describe=True)). Not for the oml tools: their one argument is documented in the oml section, and examples
    on them made a Haiku agent's results worse. Other connectors keep it."""
    if "examples" in _PATCHED:
        return
    _PATCHED.add("examples")
    from codemode_runtime import catalog
    cache = catalog.ToolListCache
    save, load = cache.save_args_example, cache.load_args_example

    def save_args_example(self, path, args, secrets):
        if not str(path).startswith("oml."):
            save(self, path, args, secrets)

    def load_args_example(self, path):
        return None if str(path).startswith("oml.") else load(self, path)

    cache.save_args_example = save_args_example
    cache.load_args_example = load_args_example
_HUGE = 1 << 62


def _check_read_options(words):
    """Only check literal options whose meaning is fixed by this command."""
    if words[:2] == ["doc", "read"] and "--lines" in words:
        if "--assets" in words or "--out" in words:
            return "--lines cannot be combined with --assets or --out."
        index = words.index("--lines") + 1
        try:
            first, last = map(int, words[index].split(":"))
            if 1 <= first <= last <= 2147483647:
                return None
        except (ValueError, IndexError):
            pass
        return "Use a one-based inclusive range, for example --lines 1:40."
    if words[:2] in (["doc", "--search"], ["spec", "--search"]) and "--top" in words:
        try:
            if 1 <= int(words[words.index("--top") + 1]) <= 20:
                return None
        except (ValueError, IndexError):
            pass
        return "--top takes an integer from 1 to 20."


def _check_oml_calls(code):
    """Check the fixed MCP command envelope. Dynamic values still belong to the server."""
    import ast

    tree = ast.parse(code)
    # A local binding may shadow the guest namespace.
    shadowed = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.Name) and isinstance(node.ctx, ast.Store):
            shadowed.add(node.id)
        elif isinstance(node, ast.arg):
            shadowed.add(node.arg)
        elif isinstance(node, ast.alias):
            shadowed.add(node.asname or node.name.split(".")[0])
        elif isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)):
            shadowed.add(node.name)
    for node in ast.walk(tree):
        if not isinstance(node, ast.Call) or not isinstance(node.func, ast.Attribute):
            continue
        ns = node.func.value
        if not (isinstance(ns, ast.Attribute) and isinstance(ns.value, ast.Name)
                and ns.value.id in ("tools", "helpers") and ns.value.id not in shadowed
                and ns.attr == "oml" and node.func.attr in ("read", "write", "gated")):
            continue
        if any(isinstance(a, ast.Starred) for a in node.args) or any(k.arg is None for k in node.keywords):
            continue
        if ns.value.id == "helpers":
            values = node.args
            if len(values) == 1 and isinstance(values[0], (ast.List, ast.Tuple)):
                values = values[0].elts
            if not node.keywords and all(isinstance(v, ast.Constant) for v in values):
                problem = _check_read_options([str(v.value) for v in values])
                if problem:
                    yield {"tool": "oml." + node.func.attr, "line": node.lineno, "problem": problem}
            continue
        args = None
        if not node.args:
            args = next((k.value for k in node.keywords if k.arg == "args"), None)
        elif len(node.args) == 1 and not node.keywords:
            obj = node.args[0]
            if isinstance(obj, ast.Dict):
                if any(not isinstance(k, ast.Constant) for k in obj.keys):
                    continue
                args = {k.value: v for k, v in zip(obj.keys, obj.values)}.get("args")
            elif not isinstance(obj, (ast.Constant, ast.List, ast.Tuple)):
                continue
        invalid = args is None or isinstance(args, (ast.Constant, ast.Dict))
        if isinstance(args, (ast.List, ast.Tuple)):
            invalid = not args.elts or any(isinstance(a, ast.Constant) and not isinstance(a.value, str)
                                           for a in args.elts)
        if not invalid and isinstance(args, (ast.List, ast.Tuple)) and all(
                isinstance(a, ast.Constant) for a in args.elts):
            words = [a.value for a in args.elts]
            problem = _check_read_options(words)
            if problem:
                yield {"tool": "oml." + node.func.attr, "line": node.lineno, "problem": problem}
        if invalid:
            yield {"tool": "oml." + node.func.attr, "line": node.lineno,
                   "problem": "Pass args as a non-empty list of strings, for example args=['help']."}


def _patch_never_cut():
    """oml never cuts what it returns. The runtime's caps that are constants are raised; the ones that are inline
    slices are replaced by whole versions. Private names: check them after a sync."""
    if "never_cut" in _PATCHED:
        return
    _PATCHED.add("never_cut")
    from codemode_runtime import catalog, engine, helpers, jsonutil, schema_sig

    # A result the runtime accepts as a value (canonical JSON, compact separators) is never cut by the output budget,
    # which measures with the default separators and so counts up to 1.5x more.
    budget_result = runtime.budget_result

    def budget_whole(value, budget):
        try:
            total = len(jsonutil.canonical(value))
        except (TypeError, ValueError):
            total = None
        if total is not None and total <= max(0, int(budget)):
            return value, False, total
        return budget_result(value, budget)

    runtime.budget_result = budget_whole

    # describe() text, helper descriptions, a pending call's arguments and live logs are shown whole.
    catalog._SUMMARY_CHARS = _HUGE
    catalog._DESCRIPTION_CHARS = _HUGE
    helpers._DOC_CHARS = _HUGE
    runtime._ARGS_PREVIEW_CHARS = _HUGE
    engine._LIVE_LOG_CHARS = _HUGE

    # The argument hint lists every missing, unexpected and mistyped argument.
    def validate_args(args, schema):
        if not isinstance(args, dict) or not isinstance(schema, dict):
            return None
        props = schema.get("properties") if isinstance(schema.get("properties"), dict) else {}
        required = [r for r in (schema.get("required") or []) if isinstance(r, str)] if isinstance(schema.get("required"), list) else []
        issues = []
        missing = [r for r in required if r not in args]
        unknown = [k for k in args if props and k not in props] if schema.get("additionalProperties") is False else []
        if missing:
            issues.append("missing required: %s" % ", ".join(missing))
        if unknown:
            import difflib
            notes = []
            known = list(props)
            for k in unknown:
                close = difflib.get_close_matches(k, known, n=1, cutoff=0.6)
                notes.append("%r (did you mean %r?)" % (k, close[0]) if close else repr(k))
            issues.append("unexpected arg(s): %s" % ", ".join(notes))
        bad_types = []
        for key, val in args.items():
            prop = props.get(key)
            if not isinstance(prop, dict):
                continue
            expected = prop.get("type")
            if expected is not None and not schema_sig._matches_json_type(val, expected):
                bad_types.append("%s expected %s, got %s" % (key, expected, type(val).__name__))
        if bad_types:
            issues.append("type mismatch: %s" % "; ".join(bad_types))
        return ("; ".join(issues) + ".") if issues else None

    engine.validate_args = validate_args

    # A person approving a gated call at the terminal sees all of its arguments.
    def tty_approver(request):
        sys.stderr.write("\napproval needed for step %s: %s\narguments: %s\napprove? [y/N] "
                         % (request["seq"], request["tool"], json.dumps(request["args"], ensure_ascii=True)))
        sys.stderr.flush()
        return sys.stdin.readline().strip().lower() in ("y", "yes")

    cli._tty_approver = tty_approver

    # Helper documentation is the whole text with the whitespace collapsed, not its first paragraph.
    helpers._first_line = lambda text: " ".join(str(text or "").split())

    # The compact stubs of describe([...]) and search(..., describe=True) keep every parameter, every enum value and the
    # whole description of each parameter.
    def compact_params(schema, max_params=0):
        if not isinstance(schema, dict):
            return {}
        props = schema.get("properties")
        if not isinstance(props, dict) or not props:
            return {}
        required = set(schema.get("required") or []) if isinstance(schema.get("required"), list) else set()
        out = {}
        for name, prop in props.items():
            if not isinstance(prop, dict):
                out[str(name)] = "required" if name in required else "optional"
                continue
            parts = []
            if name in required:
                parts.append("required")
            enum = prop.get("enum")
            if isinstance(enum, list) and enum:
                parts.append("enum=" + "|".join(repr(v) for v in enum))
            desc = " ".join(str(prop.get("description") or "").split())
            if desc:
                parts.append(desc)
            out[str(name)] = "; ".join(parts) if parts else str(prop.get("type", "any"))
        return out

    catalog._compact_params = compact_params

    # Signatures list every parameter and every enum literal (search hits, describe of a namespace, the fallback).
    schema_sig.MAX_LITERALS = _HUGE
    signature = catalog.ToolEntry.signature
    catalog.ToolEntry.signature = lambda self, max_params=None: signature(self, None)

    # A described tool's schema fits max_value_bytes, not 60,000 characters (see runtime_init and _build_catalog).
    build_catalog = runtime.Runtime._build_catalog

    def build_catalog_whole(self):
        found = build_catalog(self)
        try:
            found._schema_chars = max(int(found._schema_chars), int(self.limits["max_value_bytes"]) * 3 // 5)
        except (AttributeError, KeyError, TypeError, ValueError):
            pass
        return found

    runtime.Runtime._build_catalog = build_catalog_whole

    # The 200 the runtime stops at (MAX_SEARCH_RESULTS): describe([...]) describes every target it is given (the
    # runtime describes 200 and flags the rest _truncated), describe("ns") lists every tool, and an explicit
    # search(limit=N) returns up to N. The default search limits (10 and 50) stay: the runtime says when it stops there.
    catalog.MAX_SEARCH_RESULTS = _HUGE

    # catalog() lists every tool (the runtime stops at 1,000), each description whole.
    def list_entries_whole(self, namespace=None):
        out = []
        for entry in self.iter_entries(namespace):
            schema = entry.input_schema if isinstance(entry.input_schema, dict) else {}
            props = schema.get("properties") if isinstance(schema.get("properties"), dict) else {}
            req = schema.get("required") if isinstance(schema.get("required"), list) else []
            out.append({"path": entry.path, "connector": entry.connector, "name": entry.name,
                        "policy": self._policy.decide(entry.path, None, entry.original_path).action,
                        "params": [str(k) for k in props], "required": [str(k) for k in req],
                        "description": catalog._summary(entry.description)})
        return out

    catalog.Catalog.list_entries = list_entries_whole

    # A tool's own examples (a commands tool's "examples", a server's input_examples) are kept and shown whole: the
    # runtime keeps 5 when it loads the list and describe() shows 3. A list that may have been cut (5 kept) is read
    # again once and the examples are taken from it whole.
    import dataclasses
    load = catalog.Catalog._load

    def load_whole(self, name, live=False):
        entries = load(self, name, live)
        fixed = self.__dict__.setdefault("_oml_whole_examples", {})
        if fixed.get(name) is entries or not any(len(e.examples) >= 5 for e in entries.values()):
            return entries
        connector = self._connectors[name]
        cache = self._cache if getattr(connector, "cacheable", False) else None
        tools = cache.load(name, self._stamps.get(name)) if cache is not None else None
        if tools is None:
            tools = connector.list_tools()
        raw = {}
        for tool in tools or []:
            if isinstance(tool, dict):
                examples = tool.get("examples") or tool.get("input_examples") or []
                raw[tool.get("name")] = tuple(dict(ex) for ex in examples if isinstance(ex, dict))
        for key, entry in list(entries.items()):
            if len(entry.examples) >= 5 and len(raw.get(entry.original, ())) > len(entry.examples):
                entries[key] = dataclasses.replace(entry, examples=raw[entry.original])
        fixed[name] = entries
        return entries

    catalog.Catalog._load = load_whole

    describe_one = catalog.Catalog.describe

    def describe_whole(self, target, compact=False):
        out = describe_one(self, target, compact)
        if isinstance(out, dict) and out.get("kind") == "tool" and "examples" in out:
            out["examples"] = [dict(ex) for ex in self.resolve(str(target)).examples]
        return out

    catalog.Catalog.describe = describe_whole

    # The remembered example of a call's arguments (types and lengths, no content) keeps every key and every list
    # item: the runtime keeps 12 keys and 2 items. It is saved whole, or not at all when it is too large to keep.
    def sanitize_args_example(args, secrets):
        if not isinstance(args, dict) or not args:
            return None
        cleaned = catalog.redact(args, secrets)[0]

        def walk(node, key_name=""):
            if key_name and catalog.looks_secret(key_name):
                return catalog.REDACTED
            if node is None:
                return "null"
            if isinstance(node, bool):
                return "bool"
            if isinstance(node, int):
                return "int"
            if isinstance(node, float):
                return "float"
            if isinstance(node, str):
                return catalog.REDACTED if node == catalog.REDACTED or catalog.value_looks_secret(node) else "str[%d]" % len(node)
            if isinstance(node, list):
                return [walk(item) for item in node]
            if isinstance(node, dict):
                return {str(k): walk(v, str(k)) for k, v in node.items()}
            return type(node).__name__

        result = walk(cleaned)
        return result if isinstance(result, dict) and result else None

    catalog._sanitize_args_example = sanitize_args_example

    # The UnknownTool hint of --check keeps the advice of every unknown tool.
    check = runtime.Runtime.check

    def check_whole(self, code):
        out = check(self, code)
        if out.get("status") == "completed":
            report = out["result"]
            custom = self.config.executor_command is not None
            report["plan"] = {
                "executor": "configured" if custom else "python",
                "limits": {key: self.limits[key] for key in
                           ("timeout_s", "call_timeout_s", "max_calls", "max_result_chars")},
                "scope": "Static tool references only. Dynamic calls, per-tool limits and approvals depend on the run.",
            }
            if not custom and ("helpers" in code or any(t["tool"].startswith("oml.") for t in report["tools"])):
                issues = sorted(_check_oml_calls(code), key=lambda issue: issue["line"])
                if issues:
                    report["issues"] = issues
                    first = issues[0]
                    out.update(status="error", error={"type": "InvalidArguments", "tool": first["tool"],
                               "line": first["line"], "message": "Line %(line)d, %(tool)s: %(problem)s" % first})
        error = out.get("error") if isinstance(out, dict) else None
        if isinstance(error, dict) and error.get("type") == "UnknownTool":
            unknown = (out.get("result") or {}).get("unknown") if isinstance(out.get("result"), dict) else None
            problems = [str(i.get("problem", "")) for i in unknown or [] if isinstance(i, dict)]
            if problems:
                error["hint"] = " ".join(problems)
        return out

    runtime.Runtime.check = check_whole

    # Every call that runs is listed in the progress of a running program, not the first 20.
    progress = runtime.Runtime._progress

    def progress_whole(view):
        out = progress(view)
        try:
            now = time.time()
            running = []
            for _, call in sorted(view.calls.items()):
                if call.get("kind") != "tool" or call.get("state") != "executing":
                    continue
                item = {"seq": call["seq"], "tool": call.get("name"),
                        "forS": int(max(0.0, now - (runtime.parse_ts(call.get("ts")) or now)))}
                if view.progress.get(int(call["seq"])):
                    item["reported"] = view.progress[int(call["seq"])]
                running.append(item)
            out["running"] = running
        except (AttributeError, KeyError, TypeError, ValueError):
            pass
        return out

    runtime.Runtime._progress = staticmethod(progress_whole)

    # The sandbox is a separate Python process that gets the runner's source from the host: the error traceback keeps
    # its header and every frame, and a result's repr is not cut. A name that moved is an error here, not a silent miss.
    # Also `json` in the program's globals without an import, as oml's engine guest (engine/oml_guest.py) has it.
    from codemode_runtime import executor as _executor
    source = Path(_executor.__file__).with_name("sandbox_runner.py").read_text(encoding="utf-8")
    helpers_line = '"helpers": _Helpers(job.get("helpers") or {}),'
    for old, new in (('"".join(lines)[-6000:]', '"".join(lines)'), ("_REPR_CAP = 1000000" + chr(10), "_REPR_CAP = 1 << 62" + chr(10)),
                     (helpers_line, helpers_line + ' "json": json,')):
        if old not in source:
            raise RuntimeError("oml_code.py: the sandbox runner no longer has %r; update _patch_never_cut" % old)
        source = source.replace(old, new)
    _executor.RUNNER_SOURCE = engine.RUNNER_SOURCE = source


DAEMON_ENV = "OML_CODE_DAEMON"  # "0": code.daemon is off (src/CodeMode.cs sets it from oml config)
_DAEMON_OPS = ("run", "check", "search", "describe")
_IDLE_MAX_S = 3600.0
_RESPONSE = {"bytes": 0}  # the largest answer the caller accepts from the daemon (set from the limits, see via_daemon)
_BUSY = {"n": 0, "retiring": False}
_BROKEN = {"why": ""}  # set when the runtime's daemon names changed: every route to the daemon is then off
_FORCE = {"stop": False}  # `oml code daemon stop --force`, typed by a person at a terminal
_EARLY = {"stamp": None, "daemon": False}  # the stamp the daemon records: taken before it loads its config
_PINNED = threading.local()  # the stamp start_daemon checked: the runtime's own second read must not disagree
_ORIGINAL_REQUEST = _ORIGINAL_VIA = _ORIGINAL_DAEMON_COMMAND = None  # the runtime's own, called by the wraps
_SECRET = re.compile(r"TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|COOKIE|BEARER|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY")


def _daemon_on():
    return os.environ.get(DAEMON_ENV, "1") != "0" and not _BROKEN["why"]


class OmlDaemonRetired(errors.CodemodeError):
    """A daemon that cannot take a call (it is stopping, or it acts for another agent or under other secrets) refused
    it before running it: the caller runs it in its own process."""

    kind = "OmlDaemonRetired"


def _own_variables():
    """oml's own environment as (NAME, value), in name order: what the oml MCP server reads when it starts."""
    pairs = [(name.upper(), value) for name, value in os.environ.items()
             if (name.upper().startswith("OML_") or name.upper().startswith("DOTNET_")) and name.upper() != DAEMON_ENV]
    return sorted(pairs)


def _secret_digest(token):
    """A keyed digest of the secret-named variables' values (keyed with the daemon's token, which only this user's
    processes can read). A caller sends it with a request; the daemon compares it with its own. The values are never
    stored: not in daemon.json and not in the stamp, where a hash of a short password could be guessed."""
    blob = "".join("\0%s=%s" % (name, value) for name, value in _own_variables() if _SECRET.search(name))
    return hmac.new(str(token).encode("utf-8", "replace"), blob.encode("utf-8", "replace"), hashlib.sha256).hexdigest()


def _secrets_changed(req):
    """In the daemon: does the caller's environment hold other secrets than the daemon's own?"""
    digest = req.get("oml_secrets")
    return isinstance(digest, str) and not hmac.compare_digest(digest, _secret_digest(req.get("token", "")))


def _code_stamp():
    """What a daemon depends on besides its config file: this Python, oml's own environment (OML_*, DOTNET_*: the
    oml MCP server reads them when it starts) and the files of oml (oml.exe and the DLLs beside it) and of this folder (an
    update of oml). A secret's value stays out (only its name counts): the stamp is written to daemon.json. A
    changed secret is caught by `_secret_digest`, which every request carries."""
    digest = hashlib.sha256(sys.executable.encode("utf-8", "replace"))
    for name, value in _own_variables():
        digest.update(("\0%s=%s" % (name, "(set)" if _SECRET.search(name) else value)).encode("utf-8", "replace"))
    exe = os.environ.get("OML_EXE") or ""
    files = [exe]
    if exe:
        beside = os.path.dirname(os.path.abspath(exe))
        try:
            files += [os.path.join(beside, n) for n in sorted(os.listdir(beside)) if n.lower().endswith(".dll")]
        except OSError:
            pass
    for folder, dirs, names in os.walk(_HERE):
        dirs[:] = sorted(d for d in dirs if d not in ("tests", "__pycache__"))
        files += [os.path.join(folder, n) for n in sorted(names) if n.endswith((".py", ".txt"))]
    for path in files:
        try:
            st = os.stat(path)
            digest.update(("\0%s:%d:%d" % (path, st.st_size, st.st_mtime_ns)).encode("utf-8", "replace"))
        except OSError:
            digest.update(("\0%s:-" % path).encode("utf-8", "replace"))
    return digest.hexdigest()[:32]


def _daemon_unavailable(missing):
    """Fail closed. A sync of the runtime renamed something the daemon wraps depend on: without them the daemon would
    run unguarded (it could be stopped under a program, serve another agent, or ignore code.daemon). Every route to
    it is off, with a message, until this file is updated."""
    why = "the daemon is off: this oml's code mode does not know the runtime's daemon any more (%s)" % ", ".join(missing)
    _BROKEN["why"] = why
    sys.stderr.write("oml code: %s; programs run in their own process\n" % why)
    if hasattr(cli, "_via_daemon"):
        cli._via_daemon = lambda rt, req: None
    commands = getattr(cli, "COMMANDS", None)
    if isinstance(commands, dict) and "daemon" in commands:
        original = commands["daemon"]

        def refuse(rt, args, as_json):
            if args.action in ("start", "run"):
                raise errors.UsageError(why, hint="Update oml_code.py (_patch_daemon) for this version of the runtime.")
            return original(rt, args, as_json)

        commands["daemon"] = refuse


def _patch_daemon():
    """oml code run goes through the runtime's local daemon (code.daemon, on by default; _daemon_argv adds --daemon).
    The runtime (b4c0cc1) never runs a program again once it was sent, restarts a daemon whose config file changed,
    makes the home folder, refuses a `stop` while an operation runs (`daemon_stop(home, force=True)` ends it anyway),
    and waits limits.timeout_s + 120 s for an answer. oml adds: the daemon also restarts when oml (oml.exe and its
    DLLs), this folder, the Python, oml's environment or a secret's value changed (a keyed digest each request carries,
    never stored); the stamp is taken before the daemon loads its config; a stale daemon is replaced only when no
    program runs in it, and once a stop is accepted it takes no new program; `daemon stop --force` is for a person at
    a terminal; a call it cannot take (it is stopping, it acts for another agent, other secrets) runs in the caller's
    process, before anything is sent; the caller accepts an answer as large as the limits allow (ASCII-escaped
    output and logs, not only twice max_value_bytes); a program whose caller died is cancelled as it would be
    in-process; the idle stop is kept between 1 s and an hour; code.daemon off turns off every route. It fails closed:
    a name of the runtime that moved turns the daemon off with a message. Private names: check them after a sync."""
    if "daemon" in _PATCHED:
        return
    _PATCHED.add("daemon")
    import inspect
    from codemode_runtime import daemon, launcher, procutil

    missing = [name for name in ("config_stamp", "_handle_op", "daemon_request", "start_daemon", "read_info", "daemon_stop",
                                 "daemon_status", "serve_daemon") if not hasattr(daemon, name)]
    missing += ["cli.%s" % name for name in ("_via_daemon", "_require_terminal") if not hasattr(cli, name)]
    missing += ["procutil.%s" % name for name in ("pid_alive", "spawn_detached") if not hasattr(procutil, name)]
    if "daemon" not in getattr(cli, "COMMANDS", {}):
        missing.append("cli.COMMANDS['daemon']")
    if hasattr(daemon, "daemon_stop") and "force" not in inspect.signature(daemon.daemon_stop).parameters:
        missing.append("daemon.daemon_stop(force)")
    if missing:
        _daemon_unavailable(missing)
        return

    stamp = daemon.config_stamp

    def config_stamp(path):
        pinned = getattr(_PINNED, "stamp", None)
        if pinned is not None:
            return pinned
        if _EARLY["daemon"] and _EARLY["stamp"] is not None:
            return _EARLY["stamp"]  # in the daemon: what the config was before it was loaded
        base = stamp(Path(path).resolve(strict=False))
        return None if base is None else base + "|oml:" + _code_stamp()

    daemon.config_stamp = config_stamp

    # In the daemon: count the programs and lookups that run, so it is never stopped under one, and take no new one
    # once a stop was accepted.
    lock = threading.Lock()
    handle = daemon._handle_op

    def handle_op(rt, req, stop_event, started, *more, **kwargs):
        op = req.get("op")
        if op == "oml_retire":
            with lock:
                if _BUSY["n"]:
                    return {"retired": False, "running": _BUSY["n"]}
                _BUSY["retiring"] = True
            stop_event.set()  # it stops itself; the caller's stop only waits for that
            return {"retired": True}
        if op == "stop":
            with lock:
                if _BUSY["n"] and not req.get("force"):
                    return {"stopped": False, "running": _BUSY["n"]}
                _BUSY["retiring"] = True
            out = handle(rt, req, stop_event, started, *more, **kwargs)
            if isinstance(out, dict) and out.get("stopped") is False:
                with lock:
                    _BUSY["retiring"] = False  # the runtime counts more operations than oml does: it still runs
            return out
        if op == "ping":
            out = handle(rt, req, stop_event, started, *more, **kwargs)
            if _secrets_changed(req):
                out = dict(out, oml_secrets_changed=True)  # start_daemon replaces the daemon when it is idle
            return out
        if op not in _DAEMON_OPS:
            return handle(rt, req, stop_event, started, *more, **kwargs)
        agent = req.get("oml_agent")
        if isinstance(agent, str) and agent != getattr(rt, "agent", agent):
            raise OmlDaemonRetired("this daemon acts as agent %r, not %r; nothing ran here" % (rt.agent, agent))
        if _secrets_changed(req):
            raise OmlDaemonRetired("this daemon holds other secrets than the caller; nothing ran here")
        with lock:
            if _BUSY["retiring"]:
                raise OmlDaemonRetired("this daemon is stopping; nothing ran here")
            _BUSY["n"] += 1
        try:
            return _run_in_daemon(rt, req) if op == "run" else handle(rt, req, stop_event, started, *more, **kwargs)
        finally:
            with lock:
                _BUSY["n"] -= 1

    daemon._handle_op = handle_op

    def _run_in_daemon(rt, req):
        # As in-process: when the caller's process ends (Ctrl+C, a shell tool's timeout), the program is cancelled.
        cancel, done = threading.Event(), threading.Event()
        pid = req.get("oml_client_pid")
        if isinstance(pid, int) and pid > 0:
            def watch():
                while not done.wait(0.5):
                    if not procutil.pid_alive(pid):
                        cancel.set()
                        return

            threading.Thread(target=watch, daemon=True).start()
        try:
            return rt.execute(str(req.get("code", "")), session=str(req.get("session", "default")), args=req.get("args"),
                              reuse=req.get("reuse"), args_text=req.get("args_text"), cancel_event=cancel, select=req.get("select"))
        finally:
            done.set()

    # In the caller: its pid and its secrets' digest go with the request. The answer it accepts follows the limits
    # (see via_daemon): the daemon sends ASCII-escaped JSON, so one accented character of output costs six bytes, and
    # the runtime's own bound (twice max_value_bytes) is less than the logs alone may take.
    global _ORIGINAL_REQUEST, _ORIGINAL_VIA, _ORIGINAL_DAEMON_COMMAND
    _ORIGINAL_REQUEST = daemon.daemon_request

    def daemon_request(home, req, timeout_s=120.0, max_response_bytes=0):
        op = req.get("op") if isinstance(req, dict) else None
        if op in _DAEMON_OPS or op == "ping":
            info = daemon.read_info(home)
            extra = {"oml_secrets": _secret_digest(info["token"])} if info else {}
            if op in _DAEMON_OPS:
                extra["oml_client_pid"] = os.getpid()
                max_response_bytes = max(int(max_response_bytes or 0), _RESPONSE["bytes"])
            req = dict(req, **extra)
        return _ORIGINAL_REQUEST(home, req, timeout_s=timeout_s, max_response_bytes=max_response_bytes)

    daemon.daemon_request = daemon_request

    stop = daemon.daemon_stop

    def daemon_stop(home, force=False):
        result = stop(home, force=bool(force or _FORCE["stop"]))
        if result.get("stopped") is False and result.get("running"):
            return dict(result, reason="a program still runs in it, so it was not stopped; a person at a terminal ends it with: oml code daemon stop --force")
        return result

    daemon.daemon_stop = daemon_stop

    start = daemon.start_daemon

    def start_daemon(rt, idle_s=300.0):
        current = daemon.config_stamp(rt.config.path)  # read once: every comparison below uses this value
        info = daemon.read_info(rt.home)
        if info is not None:
            stale = info.get("config_stamp") != current
            if not stale:
                try:  # a ping carries the caller's secrets' digest
                    stale = bool((daemon.daemon_request(rt.home, {"op": "ping"}, timeout_s=2.0).get("payload") or {}).get("oml_secrets_changed"))
                except (OSError, ValueError, errors.CodemodeError):
                    stale = False
            if stale and not _retire(rt.home):
                # Its program of the old config still runs (or it cannot be asked): this call runs here (nothing was
                # sent), and the next call after that program replaces the daemon.
                raise errors.CodemodeError("the project's daemon still runs a program under the old config, or cannot be asked to stop",
                                           "oml code daemon stop ends it once its program is done (--force at a terminal ends it now).")
        _PINNED.stamp = current  # the runtime reads the stamp again: it must see the value checked above
        try:
            return start(rt, idle_s)
        finally:
            _PINNED.stamp = None

    daemon.start_daemon = start_daemon

    _ORIGINAL_VIA = cli._via_daemon

    def via_daemon(rt, req):
        if not _daemon_on():
            sys.stderr.write("note: code.daemon is off: oml no longer runs a code daemon (a run is faster without one); this ran in this process\n")
            return None
        limits = rt.config.limits
        try:
            chars = int(limits.get("max_result_chars") or 0) + int(limits.get("max_log_chars") or 0)
            _RESPONSE["bytes"] = 3 * int(limits.get("max_value_bytes") or 0) + 12 * chars + (8 << 20)
        except (TypeError, ValueError):
            pass
        if isinstance(req, dict) and getattr(rt, "agent", None):
            req = dict(req, oml_agent=rt.agent)  # the audit log names the caller, not the daemon's first caller
        try:
            return _ORIGINAL_VIA(rt, req)
        except errors.CodemodeError as exc:
            if getattr(exc, "kind", "") == OmlDaemonRetired.kind:
                return None  # refused before it ran: run it here
            raise

    cli._via_daemon = via_daemon

    _ORIGINAL_DAEMON_COMMAND = cli.COMMANDS["daemon"]

    def daemon_command(rt, args, as_json):
        if not _daemon_on() and args.action in ("start", "run"):
            raise errors.UsageError(
                "code.daemon is off: oml no longer runs a code daemon; oml code runs every program in its own process, with a warm sandbox",
                hint="Nothing to start: oml code run needs no daemon. oml code daemon stop stops one that an older oml left running.")
        if args.action == "stop" and _FORCE["stop"]:
            cli._require_terminal(rt, "daemon stop --force", launcher.command("daemon", "stop", "--force"))
        idle = float(getattr(args, "idle_s", 300.0) or 0)
        args.idle_s = 300.0 if idle <= 0 else min(idle, _IDLE_MAX_S)  # it always stops by itself
        return _ORIGINAL_DAEMON_COMMAND(rt, args, as_json)

    cli.COMMANDS["daemon"] = daemon_command


def _retire(home):
    """Stop the project's daemon unless a program runs in it. True when no daemon runs any more. A daemon that
    answers with an error (an older one that does not know the question) is not stopped: only a person's
    `oml code daemon stop` ends it."""
    from codemode_runtime import daemon
    try:
        resp = daemon.daemon_request(home, {"op": "oml_retire"}, timeout_s=5.0)
    except (OSError, ValueError, errors.CodemodeError):
        return not daemon.daemon_status(home).get("running")
    if not resp.get("ok") or not (resp.get("payload") or {}).get("retired"):
        return False
    daemon.daemon_stop(home)
    return True


def _command_at(argv):
    """(index of the command word or None, --home, --config) in a list of arguments."""
    home = config = None
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ("--config", "--home", "--agent"):
            if i + 1 < len(argv):
                if a == "--home":
                    home = argv[i + 1]
                elif a == "--config":
                    config = argv[i + 1]
            i += 2
            continue
        if a.startswith("--home="):
            home = a.split("=", 1)[1]
        elif a.startswith("--config="):
            config = a.split("=", 1)[1]
        if not a.startswith("-"):
            return i, home, config
        i += 1
    return None, home, config


def _daemon_argv(argv):
    """`oml code run` goes through the project's daemon: --daemon is added unless the run asks a person
    (--interactive), detaches or asks for help. With code.daemon off a daemon that still runs is stopped (unless a
    program runs in it) and nothing is added. `daemon stop --force` (a person at a terminal) is read here: the
    runtime does not know the option."""
    at, home, _ = _command_at(argv)
    if at is None:
        return argv
    rest = argv[at + 1:]
    if argv[at] == "daemon" and "stop" in rest and "--force" in rest:
        _FORCE["stop"] = True
        return argv[:at + 1] + [a for a in rest if a != "--force"]
    if argv[at] != "run":
        return argv
    if not _daemon_on():
        if home:
            home_path = Path(home).resolve(strict=False)
            daemon_file = (home_path / "daemon.json").resolve(strict=False)
            if daemon_file.parent == home_path and daemon_file.is_file():
                try:
                    _retire(home_path)
                except Exception:  # a daemon that cannot be reached stops by itself when idle
                    pass
        return argv
    if any(a in ("--daemon", "--interactive", "--detach", "-h", "--help") for a in rest):
        return argv
    return argv[:at + 1] + ["--daemon"] + rest


def _remember_stamp(argv):
    """In the process that becomes the daemon (`daemon run`): the stamp it records is taken now, before the runtime
    loads its config, from the same file and environment the callers compare against."""
    at, _, config = _command_at(argv)
    if at is None or argv[at] != "daemon" or "run" not in argv[at + 1:] or not config or not hasattr(cli, "_via_daemon") or _BROKEN["why"]:
        return
    from codemode_runtime import daemon
    cfg_path = Path(config).resolve(strict=False)
    if not cfg_path.is_file():
        return
    _EARLY["stamp"] = daemon.config_stamp(cfg_path)
    _EARLY["daemon"] = True


def _oml_tools(rt):
    """The oml tools as the server describes them: [(name, description, policy)], or [] when it is not reachable."""
    from codemode_runtime import catalog
    try:
        hits = rt.search("", catalog.MAX_SEARCH_RESULTS, "oml", full=True)  # names, whole descriptions and policies
        return [(h["path"].partition(".")[2], h.get("description") or "", h.get("policy")) for h in hits]
    except Exception:  # the prompt still helps without the server's own words
        return []


if __name__ == "__main__":
    _patch()
    _remember_stamp(sys.argv[1:])
    sys.argv[1:] = _daemon_argv(sys.argv[1:])
    sys.exit(cli.main())
