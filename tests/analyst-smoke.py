"""Run with python3 tests/analyst-smoke.py path/to/oml [path/to/developer/oml]."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import urllib.request

exe = Path(sys.argv[1]).resolve()
fixture = Path(__file__).parent.resolve() / "golden/fixtures/a.oml"
with tempfile.TemporaryDirectory() as folder:
    root = Path(folder).resolve()
    project = root / "analysis"
    env = dict(os.environ, LOCALAPPDATA=str(root / "user"))

    def run(*args, data="", allowed=True, cli=exe):
        proc = subprocess.run([cli, *args], text=True, input=data, capture_output=True, env=env,
                              cwd=project if project.exists() else root, timeout=90)
        assert (proc.returncode == 0) == allowed, (args, proc.returncode, proc.stderr, proc.stdout[:200])
        return proc.stdout.strip()

    assert "read-only" in run("--version")
    run("create", str(project), "--ask", data="Example\nall\ny\ny\n")
    assert (project / ".codex/hooks.json").is_file()
    assert (project / ".claude/settings.local.json").is_file()
    hooks = json.loads((project / ".github/hooks/oml.json").read_text())["hooks"]
    assert all(hooks[k][0]["type"] == "command" for k in ("sessionStart", "preCompact", "postToolUse"))
    run("create", str(project), allowed=False)
    source = project / "modules/a.oml"
    shutil.copyfile(fixture, source)
    digest = hashlib.sha256(source.read_bytes()).digest()
    for args in ("apply", "publish", "studio start", "studio publish", "studio invoke",
                 "map mock", "merge", "batch", "code run", "code serve", "stage", "install"):
        run(*args.split(), str(source), "--json", allowed=False)
    run("doc", "read", "FirstPrompt.md", "--out", str(source), allowed=False)
    run("code", "batch", data='[["apply","modules/a.oml"]]', allowed=False)
    run("code", "batch", data='[["doc","read","../outside.txt"]]', allowed=False)
    run("memory", "profile", "save", data="brief for QA")
    assert run("memory", "profile") == "brief for QA"
    assert all(b"brief for QA" not in f.read_bytes() for f in project.rglob("*") if f.is_file())
    run("memory", "profile", "forget")
    assert not run("memory", "profile")
    run("memory", "init")
    run("memory", "list")
    run("doc", "read", "FirstPrompt.md")
    assert json.loads(run("doc", "--search", "REST"))["hits"]
    queries = [["inspect", "modules/a.oml", "--own"], ["flow", "modules/a.oml", "CreateOrderFor"],
               ["describe", "modules/a.oml", "CreateOrderFor"], ["find", "CreateOrderFor", "modules/a.oml"]]
    batch = json.loads(run("code", "batch", data=json.dumps(queries)))
    assert len(batch) == 4 and all(r["code"] == 0 for r in batch)
    assert json.loads(batch[0]["output"])["name"] == "GoldA"
    assert json.loads(batch[1]["output"])["nodes"]
    assert json.loads(run("map", "build", "example", "--in", "modules"))["read"] == 1
    assert "GoldA" in run("map", "overview", "--project", "example")
    requests = [{"jsonrpc":"2.0", "id":i, "method":"tools/call", "params":{"name":"oml_query",
                  "arguments":{"args":args}}} for i, args in enumerate([["studio","publish"],["doc","read","FirstPrompt.md"]])]
    denied, ok = map(json.loads, run("mcp", data="\n".join(map(json.dumps, requests))).splitlines())
    assert "error" in denied and "result" in ok
    for cli in [exe] + [Path(p).resolve() for p in sys.argv[2:]]:
        def hook(verb, session="test"):
            return run("hooks", verb, data=json.dumps(dict(cwd=str(project), session_id=session,
                       tool_name="Bash", tool_input=dict(command="pwd"))), cli=cli)
        for field in ["sessionId", "session_id"]:
            event = json.dumps({"cwd":str(project), field:"copilot", "trigger":"auto"})
            assert run("hooks", "copilot-compact", data=event, cli=cli) == "{}"
            assert "additionalContext" not in hook("check","copilot")
            assert json.loads(run("hooks", "copilot-resume", data=event, cli=cli))["additionalContext"]
            assert run("hooks", "copilot-resume", data=event, cli=cli) == "{}"
        assert "Preserve" in hook("compact")
        hook("compacted")
        assert "additionalContext" not in hook("check", "other")
        assert "additionalContext" in hook("check")
        assert "additionalContext" not in hook("check")
    if sys.platform == "win32":
        # Install in the test user profile first with oml code setup-python.
        code = 'return helpers.oml.read("inspect","modules/a.oml","--own")["name"]'
        answer = json.loads(run("code", "run", "-", data=code))
        assert answer["result"] == "GoldA" and answer["isolation"] == "appcontainer"
        run("code", "run", "-", data='return helpers.oml.read("publish","modules/a.oml")', allowed=False)
        run("code", "run", "-", data=f'open({str(source)!r},"rb").read(1)', allowed=False)
    if sys.platform == "darwin":
        code = 'return helpers.oml.read("inspect","modules/a.oml","--own")["name"]'
        for cli in [exe] + [Path(p).resolve() for p in sys.argv[2:]]:
            assert json.loads(run("code", "run", "-", "--json", data=code, cli=cli))["result"] == "GoldA"
        for denied in ['open("FirstPrompt.md").read()', 'open("blocked.txt","w")',
                       'import subprocess; subprocess.run(["/usr/bin/true"])',
                       'import socket; socket.create_connection(("127.0.0.1",1))',
                       'return helpers.oml.read("publish","modules/a.oml")']:
            error = json.loads(run("code", "run", "-", data=denied, allowed=False))["error"]
            assert "permitted" in error or "local analysis" in error, error
        assert not (project / "blocked.txt").exists()
    dashboard = subprocess.Popen([exe, "dashboard", "--no-open"], text=True, stdout=subprocess.PIPE,
                                 cwd=project, env=env)
    try:
        url = dashboard.stdout.readline().strip()
        assert b"Compact prompt" in urllib.request.urlopen(url, timeout=5).read()
        post = urllib.request.Request(url, data=b'{"prefix":"Gold","schedule":"weekly"}',
                                      headers={"Content-Type":"application/json","Origin":url.rsplit("/", 1)[0]})
        assert urllib.request.urlopen(post, timeout=5).status == 204
        config = json.loads((project / ".oml/oml-config.json").read_text())
        assert config["library"]["autoUpdate"] == "weekly" and config["project"]["prefix"] == "Gold"
    finally:
        dashboard.terminate()
        dashboard.wait(timeout=10)
    assert hashlib.sha256(source.read_bytes()).digest() == digest
    print("Analyst smoke passed")
