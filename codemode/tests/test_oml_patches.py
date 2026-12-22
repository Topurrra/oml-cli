# oml's own patches of the runtime (codemode/oml_code.py): never cut, the daemon, and what
# the runtime now does itself (EarlierFixesStay, RuntimeNow).
import http.server
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import types
import unittest
import unittest.mock
import urllib.error
import urllib.request
from pathlib import Path

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

import oml_code  # noqa: E402
from codemode_runtime import catalog, cli, daemon, engine, errors, executor, helpers, jsonutil, runtime, schema_sig  # noqa: E402
from codemode_runtime.config import DEMO_CONFIG, config_from_dict  # noqa: E402
from codemode_runtime import procutil  # noqa: E402
from codemode_runtime.connectors import http_pool, mcp_http  # noqa: E402
from codemode_runtime.records import ExecutionStore  # noqa: E402

# The copied unit cases test the runtime as it is; the patches apply only while this module's cases run.
_SAVED = [(catalog, "_SUMMARY_CHARS"), (catalog, "_DESCRIPTION_CHARS"), (helpers, "_DOC_CHARS"),
          (runtime, "_ARGS_PREVIEW_CHARS"), (runtime, "budget_result"), (engine, "_LIVE_LOG_CHARS"),
          (engine, "validate_args"), (cli, "_tty_approver"), (cli, "_via_daemon"), (daemon, "config_stamp"),
          (daemon, "_handle_op"), (daemon, "daemon_request"), (daemon, "start_daemon"), (daemon, "daemon_stop"),
          (helpers, "_first_line"), (catalog, "_compact_params"), (schema_sig, "MAX_LITERALS"),
          (catalog.ToolEntry, "signature"), (runtime.Runtime, "_build_catalog"), (runtime.Runtime, "check"),
          (runtime.Runtime, "_progress"), (executor, "RUNNER_SOURCE"), (engine, "RUNNER_SOURCE"),
          (catalog, "MAX_SEARCH_RESULTS"), (catalog.Catalog, "list_entries"), (catalog.Catalog, "_load"),
          (catalog.Catalog, "describe"), (catalog, "_sanitize_args_example"),
          (catalog.ToolListCache, "save_args_example"), (catalog.ToolListCache, "load_args_example")]
_ORIGINAL = []


def _own(owner, name):
    """The attribute as the class holds it (a staticmethod stays one), so it can be put back."""
    return vars(owner)[name] if isinstance(owner, type) else getattr(owner, name)


def setUpModule():
    _ORIGINAL[:] = [(o, n, _own(o, n)) for o, n in _SAVED] + [(cli.COMMANDS, "daemon", cli.COMMANDS["daemon"])]
    oml_code._PATCHED.clear()
    oml_code._patch_never_cut()
    oml_code._patch_examples()
    oml_code._patch_daemon()


def tearDownModule():
    for o, n, v in _ORIGINAL:
        if isinstance(o, dict):
            o[n] = v
        else:
            setattr(o, n, v)
    oml_code._PATCHED.clear()


def _helper_docs():
    folder = Path(os.path.dirname(HERE)) / "oml_helpers"
    return helpers.describe_helpers(helpers.load_helpers(folder, 1 << 20))


class NeverCut(unittest.TestCase):
    def test_budget_counts_like_the_value_limit(self):
        value = [{"a": i, "b": "x"} for i in range(200)]
        compact = len(jsonutil.canonical(value))
        self.assertGreater(len(json.dumps(value)), compact)
        self.assertEqual(runtime.budget_result(value, compact), (value, False, compact))
        self.assertTrue(runtime.budget_result(value, compact - 1)[1])

    def test_descriptions_whole(self):
        text = "word " * 500
        self.assertEqual(catalog._summary(text), text.strip())
        self.assertEqual(len(catalog._whole("x" * 20000)), 20000)

    def test_no_oml_helper_description_ends_in_dots(self):
        docs = _helper_docs()
        for entry in docs:
            self.assertFalse(entry["doc"].endswith("..."), entry["module"])
            for fn in entry["functions"]:
                self.assertFalse(str(fn.get("doc", "")).endswith("..."), fn.get("name"))
        many = [f for e in docs for f in e["functions"] if f.get("name") == "many"][0]
        self.assertIn("the first failure raises", many["doc"])

    def test_argument_hint_lists_everything(self):
        schema = {"type": "object", "properties": {"k%d" % i: {"type": "string"} for i in range(12)},
                  "required": ["k%d" % i for i in range(12)], "additionalProperties": False}
        hint = engine.validate_args({"z%d" % i: 1 for i in range(9)}, schema)
        for i in range(12):
            self.assertIn("k%d" % i, hint)
        for i in range(9):
            self.assertIn("'z%d'" % i, hint)
        typed = {"type": "object", "properties": {"n%d" % i: {"type": "string"} for i in range(8)}}
        self.assertEqual(engine.validate_args({"n%d" % i: 1 for i in range(8)}, typed).count("expected string"), 8)


class NeverCutMore(unittest.TestCase):
    """What the runtime cut inline or by default, found in the port review."""

    def demo(self, **limits):
        folder = tempfile.mkdtemp(prefix="oml-demo-")
        self.addCleanup(shutil.rmtree, folder, True)
        raw = dict(DEMO_CONFIG, limits=dict(DEMO_CONFIG.get("limits") or {}, **limits)) if limits else DEMO_CONFIG
        rt = runtime.Runtime(config_from_dict(raw, "demo", {}), Path(folder))
        self.addCleanup(rt.close)
        return rt

    def test_helper_documentation_keeps_every_paragraph(self):
        source = '"""First.\n\nSecond paragraph.\n"""\n\ndef f():\n    """A.\n\n    B   stays."""\n'
        docs = helpers.describe_helpers({"m": source})
        self.assertEqual(docs[0]["doc"], "First. Second paragraph.")
        self.assertEqual(docs[0]["functions"][0]["doc"], "A. B stays.")
        long = " ".join(["word"] * 400)
        self.assertEqual(helpers.describe_helpers({"m": '"""%s"""\n' % long})[0]["doc"], long)

    def test_compact_stubs_keep_every_parameter_value_and_word(self):
        words = "w " * 200
        schema = {"type": "object", "required": ["p0"],
                  "properties": {"p%d" % i: {"type": "string", "description": words, "enum": ["v%d" % j for j in range(20)]} for i in range(30)}}
        stubs = catalog._compact_params(schema)
        self.assertEqual(len(stubs), 30)
        self.assertNotIn("...", stubs)
        self.assertTrue(stubs["p0"].startswith("required; enum="))
        self.assertIn("v19", stubs["p29"])
        self.assertTrue(stubs["p29"].endswith(words.strip()))

    def test_signatures_list_every_parameter_and_literal(self):
        schema = {"type": "object", "properties": dict({"p%d" % i: {"type": "string"} for i in range(20)},
                                                       mode={"enum": ["m%d" % j for j in range(15)]})}
        entry = catalog.ToolEntry("ns", "tool", "tool", "d", schema, None)
        for text in (entry.signature(), entry.signature(max_params=8), entry.signature(max_params=12), entry.signature(max_params=40)):
            self.assertNotIn(", ...)", text)
            self.assertIn("p19", text)
            self.assertIn("'m14'", text)

    def test_a_described_schema_may_take_what_the_value_limit_allows(self):
        rt = self.demo(max_value_bytes=64 * 1024 * 1024)
        self.assertEqual(rt.catalog._schema_chars, 64 * 1024 * 1024 * 3 // 5)

    def test_document_options_are_checked_only_when_literal(self):
        for argv in (["doc", "read", "a.pdf", "--lines", "2:1"],
                     ["doc", "--search", "key", "--top", "21"],
                     ["doc", "read", "a.pdf", "--lines", "1:2", "--out", "a.md"]):
            self.assertEqual(1, len(list(oml_code._check_oml_calls("tools.oml.read(args=%r)" % argv))))
        call = 'helpers.oml.read("doc", "read", "a.pdf", "--lines", "0:2")'
        self.assertEqual(1, len(list(oml_code._check_oml_calls(call))))
        self.assertEqual([], list(oml_code._check_oml_calls("def f(helpers): return " + call)))
        for arg in ("interval", "'2:4'"):
            source = "tools.oml.read(args=['doc', 'read', 'a.pdf', '--lines', %s])" % arg
            self.assertEqual([], list(oml_code._check_oml_calls(source)))

    def test_oml_check_leaves_dynamic_calls_and_local_bindings_alone(self):
        for source in ('tools.oml.read(args=argv)', 'tools.oml.read(**options)', 'tools.oml.read(command)',
                       'def show(tools): return tools.oml.read("local")', 'alias.oml.write("local")'):
            self.assertEqual(list(oml_code._check_oml_calls(source)), [], source)

    def test_unknown_tool_hint_keeps_every_problem(self):
        rt = self.demo()
        names = ["demo.%s%d" % ("x" * 500, i) for i in range(3)]
        out = rt.check("\n".join("tools.%s()" % n for n in names))
        self.assertEqual(out["error"]["type"], "UnknownTool", out)
        problems = [item["problem"] for item in out["result"]["unknown"]]
        self.assertEqual(len(problems), 3)
        self.assertGreater(len(" ".join(problems)), 1200)
        self.assertEqual(out["error"]["hint"], " ".join(problems))

    def test_error_traceback_and_repr_are_whole(self):
        rt = self.demo()
        # Distinct functions: Python folds one repeated frame into a "repeated N more times" line.
        steps = ["def f%d():\n    f%d()\n" % (i, i + 1) for i in range(200)]
        code = "".join(steps) + "def f200():\n    raise ValueError('bottom')\n\nf0()\n"
        out = rt.execute(code)
        self.assertEqual(out["status"], "error", out)
        trace = out["error"]["traceback"]
        self.assertGreater(len(trace), 6000)
        self.assertTrue(trace.startswith("Traceback (most recent call last)"))
        rt = self.demo(max_value_bytes=64 * 1024 * 1024, max_result_chars=64 * 1024 * 1024)
        out = rt.execute("class A:\n    def __repr__(self):\n        return 'x' * 2_000_000\n\nA()\n")
        self.assertEqual(out["status"], "completed", out)
        self.assertEqual(len(out["result"]), 2_000_000)
        self.assertNotIn("repr cut", out["result"])

    def test_every_running_call_is_listed(self):
        stamp = "2026-01-01T00:00:00Z"
        calls = {i: {"seq": i, "kind": "tool", "name": "demo.slow", "state": "executing", "ts": stamp} for i in range(1, 31)}
        view = types.SimpleNamespace(calls=calls, progress={3: "halfway"}, start={"ts": stamp}, passes=1)
        running = runtime.Runtime._progress(view)["running"]
        self.assertEqual(len(running), 30)
        self.assertEqual(running[2]["reported"], "halfway")

    def test_all_oml_tools_are_asked_for(self):
        seen = []
        rt = types.SimpleNamespace(search=lambda query, limit, namespace, full=False: seen.append(limit) or [])
        oml_code._oml_tools(rt)
        self.assertEqual(seen, [catalog.MAX_SEARCH_RESULTS])


class EarlierFixesStay(unittest.TestCase):
    """oml's own stopgaps for these were removed: a later change that loses the fixes fails here."""

    def test_keep_alive_retries_only_safe_methods(self):
        self.assertEqual(set(http_pool._SAFE_RETRY_METHODS), {"GET", "HEAD", "OPTIONS"})

    def test_mcp_http_refuses_redirects(self):
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                # Read the body before answering: a server that closes with unread request bytes makes Windows reset
                # the connection (WinError 10053 in the client), which is not the redirect refusal this test checks.
                self.rfile.read(int(self.headers.get("Content-Length") or 0))
                self.send_response(307)
                self.send_header("Location", "http://127.0.0.1:1/never")
                self.send_header("Content-Length", "0")
                self.end_headers()

            def log_message(self, *args):
                pass

        server = http.server.HTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            request = urllib.request.Request("http://127.0.0.1:%d/" % server.server_port, data=b"{}", method="POST")
            with self.assertRaises(urllib.error.HTTPError) as caught:
                mcp_http._NO_REDIRECT_OPENER.open(request, timeout=3)
            self.assertEqual(caught.exception.code, 307)
            caught.exception.close()
        finally:
            server.shutdown()
            server.server_close()


class _ManyTools(catalog.Connector):
    """A connector with ``count`` tools, the first with ``examples`` examples."""

    def __init__(self, count, examples=0):
        self.count, self.examples, self.listed = count, examples, 0

    def list_tools(self):
        self.listed += 1
        tools = [{"name": "t%04d" % i, "description": "tool %d" % i,
                  "inputSchema": {"type": "object", "properties": {"x": {"type": "string"}}}} for i in range(self.count)]
        if self.examples:
            tools[0]["examples"] = [{"x": "e%d" % i} for i in range(self.examples)]
        return tools

    def call(self, tool, args, ctx):
        return None


class NeverCutCatalog(unittest.TestCase):
    """The caps added later (catalog(), describe_many's flag, examples) and the 200 before them."""

    def cat(self, count, examples=0, cache=None):
        return catalog.Catalog({"ns": _ManyTools(count, examples)}, catalog.Policy(default="allow"), lambda: [], cache=cache)

    def test_describe_many_describes_every_target(self):
        cat = self.cat(250)
        out = cat.describe_many(["ns.t%04d" % i for i in range(250)] + ["ns.nope"])
        self.assertNotIn("_truncated", out)
        self.assertEqual(len(out), 251)
        self.assertEqual(out["ns.t0249"]["path"], "ns.t0249")
        self.assertIn("error", out["ns.nope"])

    def test_a_namespace_lists_every_tool_and_an_explicit_limit_is_kept(self):
        cat = self.cat(250)
        listing = cat.describe("ns")
        self.assertEqual((len(listing["tools"]), listing["toolCount"]), (250, 250))
        self.assertNotIn("toolsNotShown", listing)
        self.assertEqual(len(cat.search("", limit=240, namespace="ns")), 240)
        self.assertEqual(len(cat.search("")), catalog.DEFAULT_LISTING_RESULTS)  # the default stays (and is said)

    def test_catalog_lists_every_tool_whole(self):
        cat = self.cat(1100)
        rows = cat.list_entries()
        self.assertEqual(len(rows), 1100)
        self.assertEqual(rows[-1]["path"], "ns.t1099")
        self.assertEqual(rows[0]["params"], ["x"])
        self.assertEqual(len(cat.list_entries("ns")), 1100)

    def test_a_tools_own_examples_are_whole(self):
        cat = self.cat(3, examples=8)
        out = cat.describe("ns.t0000")
        self.assertEqual(out["examples"], [{"x": "e%d" % i} for i in range(8)])
        cat.describe("ns.t0000")
        self.assertEqual(cat._connectors["ns"].listed, 2)  # read again once, not on every describe
        few = self.cat(3, examples=4)
        self.assertEqual(len(few.describe("ns.t0000")["examples"]), 4)
        self.assertEqual(few._connectors["ns"].listed, 1)

    def test_the_remembered_arguments_keep_every_key_and_item(self):
        example = catalog._sanitize_args_example({"args": ["inspect", "A.oml", "--own", "--only", "entities"],
                                                  **{"k%d" % i: i for i in range(15)}, "token": "abc"}, [])
        self.assertEqual(example["args"], ["str[7]", "str[5]", "str[5]", "str[6]", "str[8]"])
        self.assertEqual(len(example), 17)
        self.assertEqual(example["token"], catalog.REDACTED)
        folder = tempfile.mkdtemp(prefix="oml-args-")
        self.addCleanup(shutil.rmtree, folder, True)
        cache = catalog.ToolListCache(Path(folder), 300)
        cache.save_args_example("ns.t", {"args": ["x"] * 2000}, [])  # too large to keep whole: not kept at all
        self.assertIsNone(cache.load_args_example("ns.t"))
        cache.save_args_example("ns.t", {"args": ["x"] * 5}, [])
        self.assertEqual(cache.load_args_example("ns.t"), {"args": ["str[1]"] * 5})


    def test_the_oml_tools_get_no_remembered_arguments(self):
        folder = tempfile.mkdtemp(prefix="oml-args-")
        self.addCleanup(shutil.rmtree, folder, True)
        cache = catalog.ToolListCache(Path(folder), 300)
        cache.save_args_example("oml.read", {"args": ["inspect", "A.oml"]}, [])
        self.assertIsNone(cache.load_args_example("oml.read"))
        self.assertEqual(list(Path(folder).glob("args-*.json")), [])
        cache.save_args_example("kanzo.list_tasks", {"status": "todo"}, [])
        self.assertEqual(cache.load_args_example("kanzo.list_tasks"), {"status": "str[4]"})


class RuntimeNow(unittest.TestCase):
    """What oml once wrapped and the runtime now does itself: a later change that loses it fails here."""

    def rt(self, **raw):
        folder = tempfile.mkdtemp(prefix="oml-up-")
        self.addCleanup(shutil.rmtree, folder, True)
        rt = runtime.Runtime(config_from_dict(dict(DEMO_CONFIG, **raw), "demo", {}), Path(folder))
        self.addCleanup(rt.close)
        return rt

    def test_the_frame_cap_follows_the_value_limit_also_for_warm_standbys(self):
        mib = 1 << 20
        rt = self.rt(limits={"max_value_bytes": 64 * mib})
        self.assertEqual(rt.executor._max_frame_bytes, 129 * mib)
        rt.executor.set_warm_pool(True)
        proc, _ = rt.executor.acquire()
        try:
            self.assertEqual(proc._max_frame_bytes, 129 * mib)
        finally:
            proc.kill()

    def test_max_result_chars_0_is_no_limit(self):
        rt = self.rt(limits={"max_result_chars": 0, "max_value_bytes": 8 << 20})
        out = rt.execute("'x' * 3_000_000")
        self.assertEqual(len(out["result"]), 3_000_000)
        self.assertNotIn("resultTruncated", out)

    def test_retention_uses_canonical_bytes_independently_of_display_budget(self):
        rt = self.rt(limits={"max_result_chars": 0, "max_value_bytes": 8192})
        # Six ASCII bytes per escaped character, plus the two JSON quotes.
        code = r"'\u00e9' * 1365"
        kept = rt.execute(code)
        self.assertNotIn("resultOmitted", kept)
        self.assertEqual(rt.get(kept["executionId"], full=True)["result"], "\u00e9" * 1365)
        live = rt.execute(code + " + 'x'")
        self.assertEqual(live["result"], "\u00e9" * 1365 + "x")
        self.assertNotIn("resultTruncated", live)
        self.assertIn("8193", live["resultOmitted"])
        ref = live["executionId"]
        for later in (rt.wait(ref), rt.get(ref, full=True)):
            self.assertIsNone(later["result"])
            self.assertEqual(later["resultOmitted"], live["resultOmitted"])
        for path in ("result", "result.detail", "status,result"):
            with self.assertRaisesRegex(errors.NotFoundError, "max_value_bytes"):
                rt.get(ref, select=path, full=True)
        self.assertEqual(rt.get(ref, select="status")["value"], "completed")
        null = rt.execute("None")
        self.assertNotIn("resultOmitted", null)
        self.assertIsNone(rt.get(null["executionId"], select="result")["value"])

    def test_omitted_result_can_be_selected_only_during_the_run(self):
        rt = self.rt(limits={"max_result_chars": 500, "max_value_bytes": 8192})
        code = "{'detail': 'x' * 10000, 'count': 2}"
        live = rt.execute(code)
        self.assertTrue(live["resultTruncated"])
        self.assertIn("max_value_bytes", live["resultOmitted"])
        self.assertNotIn("whole value is kept", live["hint"])
        self.assertNotIn("--select", live["hint"])
        selected = rt.execute(code, select="result.count")
        self.assertEqual(selected["value"], 2)
        self.assertEqual(selected["resultOmitted"], live["resultOmitted"])
        req = {"op": "run", "code": code, "select": ["result.detail,result.count"]}
        many = daemon._handle_op(rt, req, threading.Event(), 0.0)
        self.assertEqual(many["values"]["result.count"], 2)
        self.assertIn("result.detail", many["valuesTruncated"])
        self.assertEqual(many["resultOmitted"], live["resultOmitted"])
        self.assertNotIn("--full", many["hint"])
        with self.assertRaisesRegex(errors.NotFoundError, "max_value_bytes"):
            rt.get(many["executionId"], select="result.count")

    def test_compact_results_is_off_unless_asked_and_lossless_when_asked(self):
        code = "[{'name': 'n%d' % i, 'kind': 'k'} for i in range(5)]"
        plain = self.rt().execute(code)
        self.assertEqual(plain["result"], [{"name": "n%d" % i, "kind": "k"} for i in range(5)])
        self.assertNotIn("resultCompact", plain)
        compact = self.rt(compact_results=True).execute(code)
        self.assertTrue(compact["resultCompact"])
        rows = [dict(zip(compact["result"]["$cols"], row)) for row in compact["result"]["$rows"]]
        self.assertEqual(rows, plain["result"])

    def test_a_busy_daemon_refuses_a_plain_stop(self):
        oml_code._BUSY.update(n=0, retiring=False)
        self.addCleanup(oml_code._BUSY.update, n=0, retiring=False)
        lock = threading.Lock()
        stop = threading.Event()
        # The runtime counts an operation oml does not (a status read): the stop is refused and the daemon still
        # takes programs afterwards.
        out = daemon._handle_op(None, {"op": "stop"}, stop, 0.0, activity={"ops": 1}, state_lock=lock)
        self.assertEqual(out, {"stopped": False, "running": 1})
        self.assertFalse(stop.is_set())
        self.assertFalse(oml_code._BUSY["retiring"])
        seen = {}
        with unittest.mock.patch.object(oml_code, "_ORIGINAL_REQUEST",
                                        lambda home, req, **kw: seen.update(req=req) or {"ok": True, "payload": {"stopped": False, "running": 2}}), \
                unittest.mock.patch.object(daemon, "read_info", lambda home: {"token": "t"}):
            result = daemon.daemon_stop(Path("."))
            self.assertEqual((result["stopped"], result["running"]), (False, 2))
            self.assertIn("--force", result["reason"])
            self.assertNotIn("force", seen["req"])
            oml_code._FORCE["stop"] = True
            try:
                daemon.daemon_stop(Path("."))
            finally:
                oml_code._FORCE["stop"] = False
            self.assertTrue(seen["req"]["force"])


def _dead_pid():
    proc = subprocess.Popen([sys.executable, "-c", "pass"])
    proc.wait()
    return proc.pid


class DaemonUnits(unittest.TestCase):
    def setUp(self):
        self.saved_env = os.environ.get(oml_code.DAEMON_ENV)
        os.environ[oml_code.DAEMON_ENV] = "1"
        oml_code._BUSY.update(n=0, retiring=False)

    def tearDown(self):
        if self.saved_env is None:
            os.environ.pop(oml_code.DAEMON_ENV, None)
        else:
            os.environ[oml_code.DAEMON_ENV] = self.saved_env
        oml_code._BUSY.update(n=0, retiring=False)

    def test_run_goes_through_the_daemon_unless_a_person_is_asked(self):
        head = ["--config", "c.json", "--home", "h"]
        self.assertEqual(oml_code._daemon_argv(head + ["run", "--json", "-f", "p.py"]), head + ["run", "--daemon", "--json", "-f", "p.py"])
        self.assertEqual(oml_code._daemon_argv(head + ["--json", "run", "-"]), head + ["--json", "run", "--daemon", "-"])
        for kept in (["run", "--interactive", "x"], ["run", "--detach", "x"], ["run", "--daemon", "x"], ["run", "--help"],
                     ["approve", "ex_1"], ["get", "ex_1"], ["daemon", "start"], ["serve"]):
            self.assertEqual(oml_code._daemon_argv(head + kept), head + kept, kept)
        os.environ[oml_code.DAEMON_ENV] = "0"
        self.assertEqual(oml_code._daemon_argv(head + ["run", "x"]), head + ["run", "x"])

    def test_off_runs_here_and_refuses_to_start_one(self):
        os.environ[oml_code.DAEMON_ENV] = "0"
        self.assertIsNone(cli._via_daemon(None, {"op": "run", "code": "1"}))
        args = types.SimpleNamespace(action="start", idle_s=300.0)
        with self.assertRaises(errors.UsageError) as caught:
            cli.COMMANDS["daemon"](None, args, True)
        self.assertIn("code.daemon is off", caught.exception.message)

    def test_idle_stop_is_always_on(self):
        seen = []
        saved = oml_code._ORIGINAL_DAEMON_COMMAND
        oml_code._ORIGINAL_DAEMON_COMMAND = lambda rt, args, as_json: seen.append(args.idle_s)
        try:
            for idle in (0, -5, 10 ** 9, 42):
                cli.COMMANDS["daemon"](None, types.SimpleNamespace(action="status", idle_s=idle), True)
        finally:
            oml_code._ORIGINAL_DAEMON_COMMAND = saved
        self.assertEqual(seen, [300.0, 300.0, 3600.0, 42.0])

    def test_stamp_follows_the_environment_and_oml_files(self):
        folder = tempfile.mkdtemp(prefix="oml-stamp-")
        self.addCleanup(shutil.rmtree, folder, True)
        cfg = Path(folder) / "config.json"
        cfg.write_text("{}", encoding="utf-8")
        exe = Path(folder) / "oml.exe"
        exe.write_bytes(b"1")
        saved = {k: os.environ.get(k) for k in ("OML_EXE", "OML_STAMP_TEST")}
        try:
            os.environ["OML_EXE"] = str(exe)
            os.environ.pop("OML_STAMP_TEST", None)
            first = daemon.config_stamp(cfg)
            self.assertEqual(daemon.config_stamp(cfg), first)
            os.environ["OML_STAMP_TEST"] = "x"
            self.assertNotEqual(daemon.config_stamp(cfg), first)
            os.environ.pop("OML_STAMP_TEST")
            self.assertEqual(daemon.config_stamp(cfg), first)
            # A secret counts by its name only: no hash of its value is written to daemon.json.
            os.environ["OML_STAMP_TEST_PASSWORD"] = "one"
            with_secret = daemon.config_stamp(cfg)
            self.assertNotEqual(with_secret, first)
            os.environ["OML_STAMP_TEST_PASSWORD"] = "two"
            self.assertEqual(daemon.config_stamp(cfg), with_secret)
            os.environ.pop("OML_STAMP_TEST_PASSWORD")
            exe.write_bytes(b"22")  # an update of oml
            self.assertNotEqual(daemon.config_stamp(cfg), first)
            second = daemon.config_stamp(cfg)
            os.environ[oml_code.DAEMON_ENV] = "0"  # the switch itself is not part of it
            self.assertEqual(daemon.config_stamp(cfg), second)
        finally:
            for k, v in saved.items():
                if v is None:
                    os.environ.pop(k, None)
                else:
                    os.environ[k] = v

    def test_never_stopped_under_a_running_program(self):
        entered, release = threading.Event(), threading.Event()

        class Rt:
            def execute(self, code, **kw):
                entered.set()
                release.wait(10)
                return {"status": "completed", "result": 1}

        stop = threading.Event()
        worker = threading.Thread(target=lambda: daemon._handle_op(Rt(), {"op": "run", "code": "1"}, stop, 0.0))
        worker.start()
        self.assertTrue(entered.wait(5))
        self.assertEqual(daemon._handle_op(Rt(), {"op": "oml_retire"}, stop, 0.0), {"retired": False, "running": 1})
        self.assertFalse(stop.is_set())
        release.set()
        worker.join(5)
        self.assertEqual(daemon._handle_op(Rt(), {"op": "oml_retire"}, stop, 0.0), {"retired": True})
        self.assertTrue(stop.is_set())
        # A call that reaches a stopping daemon is refused before it runs; the caller then runs it itself.
        with self.assertRaises(oml_code.OmlDaemonRetired):
            daemon._handle_op(Rt(), {"op": "run", "code": "1"}, stop, 0.0)

    def test_a_refused_call_runs_in_the_caller(self):
        def refused(rt, req):
            exc = errors.CodemodeError("this daemon is stopping")
            exc.kind = "OmlDaemonRetired"
            raise exc

        def lost(rt, req):
            raise daemon.DaemonDeliveryError("lost connection")

        rt = types.SimpleNamespace(config=types.SimpleNamespace(limits={"timeout_s": 1800}))
        for inner, expect in ((refused, None), (lost, daemon.DaemonDeliveryError)):
            saved = oml_code._ORIGINAL_VIA
            oml_code._ORIGINAL_VIA = inner
            try:
                if expect is None:
                    self.assertIsNone(cli._via_daemon(rt, {"op": "run"}))
                else:  # sent: it may have run, so it is never run a second time here
                    with self.assertRaises(expect):
                        cli._via_daemon(rt, {"op": "run"})
            finally:
                oml_code._ORIGINAL_VIA = saved

    def test_caller_waits_as_long_as_a_program_may_run(self):
        # The runtime's own wait since b4c0cc1 (limits.timeout_s + 120 s); oml adds its pid and secrets' digest.
        seen = {}

        def fake(home, req, timeout_s=120.0, max_response_bytes=0):
            seen.update(req=req, timeout=timeout_s)
            return {"ok": True, "payload": {}}

        folder = tempfile.mkdtemp(prefix="oml-wait-")
        self.addCleanup(shutil.rmtree, folder, True)
        rt = types.SimpleNamespace(config=types.SimpleNamespace(limits={"timeout_s": 1800, "max_value_bytes": 1 << 20}),
                                   home=Path(folder), agent=None)
        with unittest.mock.patch.object(oml_code, "_ORIGINAL_REQUEST", fake),                 unittest.mock.patch.object(daemon, "start_daemon", lambda rt, idle_s=300.0: {}):
            cli._via_daemon(rt, {"op": "run", "code": "1"})
            self.assertEqual((seen["timeout"], seen["req"]["oml_client_pid"]), (1920.0, os.getpid()))
            daemon.daemon_request(Path(folder), {"op": "ping"}, timeout_s=2.0)
            self.assertEqual(seen["timeout"], 2.0)
            self.assertNotIn("oml_client_pid", seen["req"])

    def test_a_program_whose_caller_died_is_cancelled(self):
        got = {}

        class Rt:
            def execute(self, code, **kw):
                got["cancelled"] = kw["cancel_event"].wait(5)
                return {"status": "error"}

        daemon._handle_op(Rt(), {"op": "run", "code": "1", "oml_client_pid": _dead_pid()}, threading.Event(), 0.0)
        self.assertTrue(got["cancelled"])

        class Alive:
            def execute(self, code, **kw):
                got["alive"] = kw["cancel_event"].wait(1.2)
                return {}

        daemon._handle_op(Alive(), {"op": "run", "code": "1", "oml_client_pid": os.getpid()}, threading.Event(), 0.0)
        self.assertFalse(got["alive"])

    def test_the_answer_limit_follows_the_limits(self):
        seen = {}

        def fake(home, req, timeout_s=120.0, max_response_bytes=0):
            seen.update(cap=max_response_bytes)
            return {"ok": True}

        mib = 1 << 20
        limits = {"timeout_s": 1800, "max_value_bytes": 64 * mib, "max_result_chars": 64 * mib, "max_log_chars": 64 * mib}
        rt = types.SimpleNamespace(config=types.SimpleNamespace(limits=limits), agent="a")
        saved = oml_code._ORIGINAL_REQUEST, oml_code._ORIGINAL_VIA
        oml_code._ORIGINAL_REQUEST = fake
        oml_code._ORIGINAL_VIA = lambda rt, req: daemon.daemon_request(Path("."), req, max_response_bytes=2 * 64 * mib + mib)
        try:
            cli._via_daemon(rt, {"op": "run", "code": "1"})
        finally:
            oml_code._ORIGINAL_REQUEST, oml_code._ORIGINAL_VIA = saved
        # 64 MB of logs and of result, every character an escape of six bytes (twelve for an astral one), and the
        # runtime's own 2 x max_value_bytes + 1 MB (129 MB) is less than the logs alone.
        self.assertGreaterEqual(seen["cap"], 12 * 64 * mib)
        self.assertGreater(seen["cap"], 6 * 64 * mib + 3 * 64 * mib)

    def test_stop_waits_for_a_running_program(self):
        entered, release = threading.Event(), threading.Event()

        class Rt:
            def execute(self, code, **kw):
                entered.set()
                release.wait(10)
                return {"status": "completed"}

        stop = threading.Event()
        worker = threading.Thread(target=lambda: daemon._handle_op(Rt(), {"op": "run", "code": "1"}, stop, 0.0))
        worker.start()
        self.assertTrue(entered.wait(5))
        self.assertEqual(daemon._handle_op(Rt(), {"op": "stop"}, stop, 0.0), {"stopped": False, "running": 1})
        self.assertFalse(stop.is_set())
        # A person's --force ends it, and a call that arrives meanwhile is refused (it runs in its caller).
        self.assertEqual(daemon._handle_op(Rt(), {"op": "stop", "force": True}, stop, 0.0), {"stopped": True, "pid": os.getpid()})
        self.assertTrue(stop.is_set())
        with self.assertRaises(oml_code.OmlDaemonRetired):
            daemon._handle_op(Rt(), {"op": "run", "code": "1"}, stop, 0.0)
        release.set()
        worker.join(5)

    def test_retire_never_stops_a_daemon_that_answers_with_an_error(self):
        answers = [{"ok": False, "error": {"type": "UsageError", "message": "unknown daemon op"}},
                   {"ok": True, "payload": {"retired": False, "running": 1}}]
        for answer in answers:
            with unittest.mock.patch.object(oml_code, "_ORIGINAL_REQUEST", lambda *a, **k: answer), \
                    unittest.mock.patch.object(daemon, "daemon_stop", side_effect=AssertionError("stopped")):
                self.assertFalse(oml_code._retire(Path(".")))

    def test_force_is_read_before_the_runtime_sees_the_arguments(self):
        head = ["--config", "c.json", "--home", "h"]
        try:
            self.assertEqual(oml_code._daemon_argv(head + ["--json", "daemon", "stop", "--force"]), head + ["--json", "daemon", "stop"])
            self.assertTrue(oml_code._FORCE["stop"])
        finally:
            oml_code._FORCE["stop"] = False
        self.assertEqual(oml_code._daemon_argv(head + ["daemon", "status"]), head + ["daemon", "status"])
        self.assertFalse(oml_code._FORCE["stop"])

    def test_force_needs_a_terminal(self):
        refused = errors.TerminalRequired("no terminal")
        seen = []
        saved = cli._require_terminal
        cli._require_terminal = lambda rt, what, give: seen.append(what) or (_ for _ in ()).throw(refused)
        oml_code._FORCE["stop"] = True
        try:
            with self.assertRaises(errors.TerminalRequired):
                cli.COMMANDS["daemon"](None, types.SimpleNamespace(action="stop", idle_s=300.0), True)
        finally:
            oml_code._FORCE["stop"] = False
            cli._require_terminal = saved
        self.assertEqual(seen, ["daemon stop --force"])

    def test_a_secret_is_compared_by_a_keyed_digest(self):
        name = "OML_DIGEST_TEST_PASSWORD"
        saved = os.environ.get(name)
        try:
            os.environ[name] = "one"
            first = oml_code._secret_digest("token-a")
            self.assertEqual(oml_code._secret_digest("token-a"), first)
            self.assertNotEqual(oml_code._secret_digest("token-b"), first)  # keyed with the daemon's token
            self.assertNotIn("one", first)
            os.environ[name] = "two"
            self.assertNotEqual(oml_code._secret_digest("token-a"), first)
            # A variable that is not a secret is not part of it.
            os.environ[name] = "one"
            os.environ["OML_DIGEST_TEST_PLAIN"] = "x"
            self.assertEqual(oml_code._secret_digest("token-a"), first)
        finally:
            os.environ.pop("OML_DIGEST_TEST_PLAIN", None)
            if saved is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = saved

    def test_a_daemon_with_other_secrets_or_another_agent_refuses_before_it_runs(self):
        ran = []

        class Rt:
            agent = "alice"

            def execute(self, code, **kw):
                ran.append(code)
                return {"status": "completed"}

        name = "OML_DIGEST_TEST_PASSWORD"
        saved = os.environ.get(name)
        os.environ[name] = "one"
        try:
            good = oml_code._secret_digest("t")
            stop = threading.Event()
            run = {"op": "run", "code": "1", "token": "t", "oml_secrets": good}
            self.assertEqual(daemon._handle_op(Rt(), dict(run, oml_agent="alice"), stop, 0.0), {"status": "completed"})
            with self.assertRaises(oml_code.OmlDaemonRetired):
                daemon._handle_op(Rt(), dict(run, oml_agent="bob"), stop, 0.0)
            os.environ[name] = "two"  # the daemon's own environment is the changed one here
            with self.assertRaises(oml_code.OmlDaemonRetired):
                daemon._handle_op(Rt(), dict(run, oml_agent="alice"), stop, 0.0)
            ping = daemon._handle_op(Rt(), {"op": "ping", "token": "t", "oml_secrets": good}, stop, 0.0)
            self.assertTrue(ping["oml_secrets_changed"])
            ping = daemon._handle_op(Rt(), {"op": "ping", "token": "t", "oml_secrets": oml_code._secret_digest("t")}, stop, 0.0)
            self.assertNotIn("oml_secrets_changed", ping)
        finally:
            if saved is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = saved
        self.assertEqual(ran, ["1"])

    def test_the_caller_names_its_agent(self):
        seen = {}
        saved = oml_code._ORIGINAL_VIA
        oml_code._ORIGINAL_VIA = lambda rt, req: seen.update(req=req)
        try:
            rt = types.SimpleNamespace(config=types.SimpleNamespace(limits={"timeout_s": 60}), agent="bob")
            cli._via_daemon(rt, {"op": "run", "code": "1"})
        finally:
            oml_code._ORIGINAL_VIA = saved
        self.assertEqual(seen["req"]["oml_agent"], "bob")

    def test_the_stamp_covers_the_dlls_beside_oml_and_is_taken_before_the_config_loads(self):
        folder = tempfile.mkdtemp(prefix="oml-stamp-")
        self.addCleanup(shutil.rmtree, folder, True)
        cfg = Path(folder) / "config.json"
        cfg.write_text("{}", encoding="utf-8")
        exe = Path(folder) / "oml.exe"
        exe.write_bytes(b"1")
        dll = Path(folder) / "OmlCli.Core.dll"
        dll.write_bytes(b"1")
        saved = os.environ.get("OML_EXE")
        os.environ["OML_EXE"] = str(exe)
        try:
            first = daemon.config_stamp(cfg)
            dll.write_bytes(b"22")
            second = daemon.config_stamp(cfg)
            self.assertNotEqual(second, first)
            # In the daemon process the stamp is the one taken at its start, whatever the file became since.
            oml_code._EARLY.update(stamp="early", daemon=True)
            try:
                cfg.write_text('{"limits": {}}', encoding="utf-8")
                self.assertEqual(daemon.config_stamp(cfg), "early")
            finally:
                oml_code._EARLY.update(stamp=None, daemon=False)
            self.assertNotEqual(daemon.config_stamp(cfg), second)
            # start_daemon reads it once and the runtime's own second read sees that value.
            oml_code._PINNED.stamp = "pinned"
            try:
                self.assertEqual(daemon.config_stamp(cfg), "pinned")
            finally:
                oml_code._PINNED.stamp = None
        finally:
            if saved is None:
                os.environ.pop("OML_EXE", None)
            else:
                os.environ["OML_EXE"] = saved

    def test_the_early_stamp_is_taken_for_the_daemon_process_only(self):
        folder = tempfile.mkdtemp(prefix="oml-stamp-")
        self.addCleanup(shutil.rmtree, folder, True)
        cfg = Path(folder) / "config.json"
        cfg.write_text("{}", encoding="utf-8")
        try:
            oml_code._remember_stamp(["--config", str(cfg), "--home", folder, "run", "1"])
            self.assertFalse(oml_code._EARLY["daemon"])
            before = daemon.config_stamp(cfg)
            oml_code._remember_stamp(["--config", str(cfg), "--home", folder, "--agent=a", "daemon", "run", "--idle-s", "5"])
            self.assertTrue(oml_code._EARLY["daemon"])
            self.assertEqual(oml_code._EARLY["stamp"], before)
        finally:
            oml_code._EARLY.update(stamp=None, daemon=False)

    def test_a_runtime_that_lost_a_name_turns_the_daemon_off(self):
        saved = [(cli, "_via_daemon", cli._via_daemon), (daemon, "read_info", daemon.read_info),
                 (cli.COMMANDS, "daemon", cli.COMMANDS["daemon"])]
        patched = set(oml_code._PATCHED)
        try:
            del daemon.read_info  # a sync renamed it
            oml_code._PATCHED.discard("daemon")
            with unittest.mock.patch.object(sys, "stderr", new=types.SimpleNamespace(write=lambda text: None, flush=lambda: None)):
                oml_code._patch_daemon()
            self.assertIn("read_info", oml_code._BROKEN["why"])
            self.assertFalse(oml_code._daemon_on())
            head = ["--config", "c.json", "--home", "h"]
            self.assertEqual(oml_code._daemon_argv(head + ["run", "x"]), head + ["run", "x"])  # no --daemon
            self.assertIsNone(cli._via_daemon(None, {"op": "run", "code": "1"}))
            for action in ("start", "run"):
                with self.assertRaises(errors.UsageError) as caught:
                    cli.COMMANDS["daemon"](None, types.SimpleNamespace(action=action, idle_s=300.0), True)
                self.assertIn("the daemon is off", caught.exception.message)
        finally:
            oml_code._BROKEN["why"] = ""
            daemon.read_info = saved[1][2]
            cli._via_daemon = saved[0][2]
            cli.COMMANDS["daemon"] = saved[2][2]
            oml_code._PATCHED.clear()
            oml_code._PATCHED.update(patched)


class DaemonProcesses(unittest.TestCase):
    """The real thing: oml_code.py as `oml code` starts it, with the runtime's demo connector (no oml needed)."""

    def setUp(self):
        self.folder = Path(tempfile.mkdtemp(prefix="oml-daemon-"))
        self.home = self.folder / "home"
        self.cfg = self.folder / "config.json"
        self.write_config("allow")
        self.env = dict(os.environ, **{oml_code.DAEMON_ENV: "1"})
        self.addCleanup(self.cleanup)

    def cleanup(self):
        self.run_code(["daemon", "stop"])
        shutil.rmtree(self.folder, True)

    def write_config(self, default, timeout_s=60, limits=None):
        self.cfg.write_text(json.dumps({"connectors": {"demo": {"type": "demo"}}, "policy": {"default": default},
                                        "limits": dict(limits or {}, timeout_s=timeout_s)}), encoding="utf-8")

    def start_code(self, argv):
        return subprocess.Popen([sys.executable, "-I", os.path.join(os.path.dirname(HERE), "oml_code.py"),
                                 "--config", str(self.cfg), "--home", str(self.home), "--json"] + argv,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, stdin=subprocess.DEVNULL, env=self.env,
                                cwd=str(self.folder))

    def run_code(self, argv):
        proc = self.start_code(argv)
        out, err = proc.communicate(timeout=120)
        try:
            value = json.loads(out.decode("utf-8"))
        except ValueError:
            value = None
        return proc.returncode, value, err.decode("utf-8", "replace")

    def daemon_pid(self):
        info = daemon.read_info(self.home)
        return info and info.get("pid")

    def test_runs_reuse_one_daemon_and_a_config_change_takes_effect(self):
        code, out, err = self.run_code(["run", "len(tools.demo.list_notes())"])
        self.assertEqual((code, out["result"]), (0, 10), err)
        first = self.daemon_pid()
        self.assertTrue(first and procutil.pid_alive(first))
        code, out, _ = self.run_code(["run", "1 + 1"])
        self.assertEqual((out["result"], self.daemon_pid()), (2, first))
        # The pass ran in the daemon: its pid is in the execution's log.
        entries = ExecutionStore(self.home).read(out["executionId"])
        self.assertEqual([e["pid"] for e in entries if e["type"] == "pass_start"], [first])
        time.sleep(0.05)
        self.write_config("deny")
        code, out, err = self.run_code(["run", "tools.demo.list_notes()"])
        self.assertNotEqual(code, 0, out)
        self.assertEqual(out["error"]["type"], "PolicyDenied", out)
        second = self.daemon_pid()
        self.assertNotEqual(second, first)
        self.assertFalse(procutil.pid_alive(first))
        # The idle stop: a daemon started for this case is 300 s, here a short one stops by itself.
        self.run_code(["daemon", "stop"])
        code, out, _ = self.run_code(["daemon", "start", "--idle-s", "1"])
        pid = out.get("pid")
        deadline = time.monotonic() + 15
        while procutil.pid_alive(pid) and time.monotonic() < deadline:
            time.sleep(0.2)
        self.assertFalse(procutil.pid_alive(pid))
        self.assertIsNone(daemon.read_info(self.home))

    def test_config_change_never_stops_a_running_program(self):
        slow = self.start_code(["run", "n = 0\nfor i in range(30_000_000):\n    n += i\nn"])
        deadline = time.monotonic() + 30
        while not self.daemon_pid() and time.monotonic() < deadline:
            time.sleep(0.05)
        first = self.daemon_pid()
        time.sleep(1.0)  # the slow program is running in it
        self.write_config("allow", timeout_s=61)
        code, out, err = self.run_code(["run", "3"])
        self.assertEqual((code, out["result"]), (0, 3), err)
        self.assertEqual(self.daemon_pid(), first)  # not stopped under the slow program; "3" ran in the caller
        entries = ExecutionStore(self.home).read(out["executionId"])
        self.assertNotIn(first, [e["pid"] for e in entries if e["type"] == "pass_start"])
        out, _ = slow.communicate(timeout=120)
        self.assertEqual(json.loads(out.decode("utf-8"))["result"], sum(range(30_000_000)))
        code, out, _ = self.run_code(["run", "4"])  # now the old daemon is replaced
        self.assertEqual(out["result"], 4)
        self.assertNotEqual(self.daemon_pid(), first)

    def test_a_killed_caller_cancels_its_program(self):
        slow = self.start_code(["run", "n = 0\nwhile True:\n    n += 1"])
        deadline = time.monotonic() + 30
        while not self.daemon_pid() and time.monotonic() < deadline:
            time.sleep(0.05)
        time.sleep(1.5)
        slow.kill()
        slow.communicate()
        store = ExecutionStore(self.home)
        deadline = time.monotonic() + 15
        status = None
        while time.monotonic() < deadline:
            ids = sorted(p.stem for p in (self.home / "executions").glob("ex_*.jsonl"))
            status = store.view(ids[-1]).status if ids else None
            if status not in (None, "running"):
                break
            time.sleep(0.2)
        self.assertNotIn(status, (None, "running", "completed"))

    def test_off_runs_here_and_stops_a_daemon_that_runs(self):
        self.run_code(["run", "1"])
        first = self.daemon_pid()
        self.assertTrue(first)
        self.env[oml_code.DAEMON_ENV] = "0"
        code, out, err = self.run_code(["run", "5"])
        self.assertEqual(out["result"], 5)
        entries = ExecutionStore(self.home).read(out["executionId"])
        self.assertNotIn(first, [e["pid"] for e in entries if e["type"] == "pass_start"])
        self.assertIsNone(daemon.read_info(self.home))
        # The product asks the daemon to stop and waits up to 3 s; on a loaded machine its exit can come later.
        # Poll up to 15 s: the claim is that it stops, not how fast the machine is.
        deadline = time.monotonic() + 15
        while procutil.pid_alive(first) and time.monotonic() < deadline:
            time.sleep(0.2)
        self.assertFalse(procutil.pid_alive(first))
        code, out, err = self.run_code(["run", "--daemon", "6"])
        self.assertEqual(out["result"], 6)
        self.assertIn("code.daemon is off", err)
        self.assertIsNone(daemon.read_info(self.home))
        code, out, _ = self.run_code(["daemon", "start"])
        self.assertEqual((code, out["error"]["type"]), (2, "UsageError"))
        self.assertIsNone(daemon.read_info(self.home))

    def test_a_pause_waits_for_a_person(self):
        self.write_config("ask")
        code, out, err = self.run_code(["run", "tools.demo.list_notes()"])
        self.assertEqual((code, out["status"]), (3, "paused"), err)
        code, out, _ = self.run_code(["approve", out["executionId"]])
        self.assertEqual((code, out["error"]["type"]), (2, "TerminalRequired"))

    def test_output_that_runs_in_process_comes_back_whole_through_the_daemon(self):
        # 25 million accented characters: ASCII-escaped on the daemon's socket they are 150 MB, more than the
        # runtime's own answer bound (2 x max_value_bytes + 1 MB = 129 MB).
        mib = 1 << 20
        self.write_config("allow", limits={"max_value_bytes": 64 * mib, "max_log_chars": 64 * mib, "max_result_chars": 64 * mib})
        code, out, err = self.run_code(["run", "print(chr(233) * 25_000_000)"])
        self.assertEqual(code, 0, (out or err)[:500] if isinstance(out, str) else (str(out)[:500], err[:500]))
        self.assertEqual(out["status"], "completed", str(out)[:500])
        self.assertEqual(len(out["logs"].strip()), 25_000_000)
        self.assertTrue(self.daemon_pid())
        entries = ExecutionStore(self.home).read(out["executionId"])
        self.assertEqual([e["pid"] for e in entries if e["type"] == "pass_start"], [self.daemon_pid()])  # it ran in the daemon

    def test_stop_never_ends_a_running_program(self):
        slow = self.start_code(["run", "n = 0\nfor i in range(30_000_000):\n    n += i\nn"])
        deadline = time.monotonic() + 30
        while not self.daemon_pid() and time.monotonic() < deadline:
            time.sleep(0.05)
        first = self.daemon_pid()
        time.sleep(1.0)  # the slow program is running in it
        code, out, err = self.run_code(["daemon", "stop"])
        self.assertEqual((out["stopped"], out["running"]), (False, 1), (out, err))
        self.assertEqual(self.daemon_pid(), first)
        out, _ = slow.communicate(timeout=120)
        self.assertEqual(json.loads(out.decode("utf-8"))["result"], sum(range(30_000_000)))
        code, out, _ = self.run_code(["daemon", "stop"])
        self.assertTrue(out["stopped"])
        self.assertIsNone(daemon.read_info(self.home))

    def test_force_is_for_a_person_at_a_terminal(self):
        slow = self.start_code(["run", "n = 0\nfor i in range(30_000_000):\n    n += i\nn"])
        deadline = time.monotonic() + 30
        while not self.daemon_pid() and time.monotonic() < deadline:
            time.sleep(0.05)
        time.sleep(1.0)
        code, out, err = self.run_code(["daemon", "stop", "--force"])  # stdin is not a terminal here
        self.assertEqual((code, out["error"]["type"]), (2, "TerminalRequired"), (out, err))
        self.assertTrue(self.daemon_pid())
        out, _ = slow.communicate(timeout=120)
        self.assertEqual(json.loads(out.decode("utf-8"))["result"], sum(range(30_000_000)))

    def test_two_agents_on_one_project_each_get_their_own_audit_entries(self):
        code, out, err = self.run_code(["--agent", "alice", "run", "1"])
        self.assertEqual(out["result"], 1, err)
        daemon_pid = self.daemon_pid()
        first = ExecutionStore(self.home).read(out["executionId"])
        self.assertEqual(first[0]["agent"], "alice")
        self.assertEqual([e["pid"] for e in first if e["type"] == "pass_start"], [daemon_pid])
        code, out, err = self.run_code(["--agent", "bob", "run", "2"])
        self.assertEqual(out["result"], 2, err)
        second = ExecutionStore(self.home).read(out["executionId"])
        self.assertEqual(second[0]["agent"], "bob")  # not alice, whose daemon it is
        self.assertNotIn(daemon_pid, [e["pid"] for e in second if e["type"] == "pass_start"])  # it ran in bob's process
        self.assertEqual(self.daemon_pid(), daemon_pid)
        code, out, err = self.run_code(["--agent", "alice", "run", "3"])
        again = ExecutionStore(self.home).read(out["executionId"])
        self.assertEqual(again[0]["agent"], "alice")
        self.assertEqual([e["pid"] for e in again if e["type"] == "pass_start"], [daemon_pid])

    def test_a_changed_secret_replaces_the_daemon_without_writing_it_down(self):
        name = "OML_DAEMON_TEST_PASSWORD"
        self.env[name] = "first-value"
        code, out, err = self.run_code(["run", "1"])
        self.assertEqual(out["result"], 1, err)
        first = self.daemon_pid()
        self.assertTrue(first)
        code, out, err = self.run_code(["run", "2"])
        self.assertEqual(self.daemon_pid(), first)
        info = (self.home / "daemon.json").read_text(encoding="ascii")
        self.assertNotIn("first-value", info)
        self.env[name] = "second-value"
        code, out, err = self.run_code(["run", "3"])
        self.assertEqual(out["result"], 3, err)
        self.assertNotEqual(self.daemon_pid(), first)
        self.assertFalse(procutil.pid_alive(first))
        self.assertNotIn("second-value", (self.home / "daemon.json").read_text(encoding="ascii"))


if __name__ == "__main__":
    unittest.main()
