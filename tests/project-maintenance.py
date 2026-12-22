"""Run with Python 3.9+ and the Developer and Analyst executable paths, in that order."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
from urllib.parse import parse_qs, urlsplit
from urllib.request import Request, urlopen


class Bridge(BaseHTTPRequestHandler):
    signed_in = False
    downloads = []

    def log_message(self, *args):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if "id" not in request:
            self.send_response(202)
            self.end_headers()
            return
        if request["method"] == "initialize":
            result = dict(protocolVersion="2025-06-18", capabilities={"tools": {}},
                          serverInfo={"name": "fixture", "version": "1"})
        elif request["method"] == "tools/list":
            result = {"tools": [dict(name=name, inputSchema=dict(type="object", properties={}))
                                for name in ("status", "listApplications", "listModules", "downloadModule")]}
        else:
            params = request["params"]
            name = params["name"]
            apps = ["ExampleOrders", "OtherExample"]
            if name == "status":
                payload = dict(Connections=[dict(Ready=self.signed_in, Host="test.invalid", User="tester")])
            elif name in ("listApplications", "listModules"):
                rows = [dict(Name=a, StudioFlags=[]) if name == "listApplications" else
                        dict(Name=a + "_CS", ApplicationName=a, Version=1, Kind="Espace",
                             StudioFlags=[], IsActive=True, ESpaceKind="CrossDevice") for a in apps]
                payload = dict(Result=dict(Total=2, Returned=2, Items=rows))
            else:
                assert name == "downloadModule", name
                a = params["arguments"]
                dest = Path(a["outputDir"]).resolve()
                assert workspace in dest.parents
                dest.mkdir(exist_ok=True, parents=True)
                target = dest / "download.oml"
                target.write_bytes(b"fixture")
                self.downloads.append(a["module"])
                payload = dict(Result=dict(Path=str(target), Version=1, VersionId=1, IsPublished=True))
            result = dict(content=[dict(type="text", text=json.dumps(payload))], isError=False)
        body = json.dumps(dict(jsonrpc="2.0", id=request["id"], result=result)).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


dev, analyst = [Path(p).resolve() for p in sys.argv[1:]]
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp).resolve()
    home = root / "local"
    env = dict(os.environ, LOCALAPPDATA=str(home))

    def run(cli, *args, data="", ok=True):
        result = subprocess.run([cli, *args], input=data, cwd=workspace if workspace.exists() else root,
                                capture_output=True, text=True, env=env, timeout=60)
        assert (result.returncode == 0) == ok, (args, result.stderr, result.stdout[:400])
        return result

    for cli in (dev, analyst):
        for mode in ("auto", "notify", "off"):
            workspace = root / (("dev-" if cli == dev else "analyst-") + mode)
            if cli == dev:
                run(cli, "create", str(workspace), "--no-library", "--no-doctor", "--hooks", "all")
            else:
                run(cli, "create", str(workspace), "--ask", data="example\nall\ny\ny\n")
            config = workspace / ".oml/oml-config.json"
            config.write_text(json.dumps({"project": {"prefix": "example", "autoRefresh": mode}}))
            skill = workspace / "skill/SKILL.md"
            agents = workspace / "AGENTS.md"
            hook = workspace / ".claude/settings.local.json"
            removed = workspace / ".github/hooks/oml.json"
            removed.unlink()
            local = workspace / "skill/notes.md"
            for p in (agents, hook, local):
                p.write_text('{"custom":true}')
            receipts = home / "oml-cli/refresh"
            receipt = max(receipts.glob("*.json"), key=lambda p: p.stat().st_mtime_ns)
            state = json.loads(receipt.read_text())
            state["Build"] = "older build"
            expected = skill.read_bytes()
            skill.write_bytes(expected + b"\nprior template")
            state["Files"]["skill/SKILL.md"] = hashlib.sha256(skill.read_bytes()).hexdigest().upper()
            receipt.write_text(json.dumps(state))
            before = skill.read_bytes()
            dry = json.loads(run(cli, "project", "refresh", "--dry-run").stdout)
            assert "skill/SKILL.md" in dry["updates"] and skill.read_bytes() == before, dry
            assert "AGENTS.md" in dry["conflicts"] and ".claude/settings.local.json" in dry["conflicts"]
            first = run(cli, "doc", "read", "AGENTS.md")
            assert (skill.read_bytes() == expected) == (mode == "auto"), (mode, first.stderr)
            assert ("updates available" in first.stderr) == (mode == "notify")
            run(cli, "project", "refresh")
            assert skill.read_bytes() == expected
            assert not removed.exists()
            assert all(p.read_text() == '{"custom":true}' for p in (agents, hook, local))
            assert not json.loads(run(cli, "project", "refresh", "--dry-run").stdout).get("updates")
        dashboard = subprocess.Popen([cli, "dashboard", "--no-open"], text=True, stdout=subprocess.PIPE,
                                     cwd=workspace, env=env)
        try:
            url = dashboard.stdout.readline().strip()
            if cli == dev:
                url = json.loads(url)["url"]
            parts = urlsplit(url)
            origin = f"{parts.scheme}://{parts.netloc}"
            headers = {"Origin": origin, "Content-Type": "application/json"}

            def post(route, data):
                request = Request(route, data=json.dumps(data).encode(), headers=headers)
                with urlopen(request, timeout=15) as response:
                    return json.loads(response.read() or b"{}")

            if cli == dev:
                headers["X-Oml-Key"] = parse_qs(parts.query)["key"][0]
                settings = {"dir": str(workspace)}
                status = post(origin + "/api/config/refresh", settings)
                assert "AGENTS.md" in status["conflicts"], status
                post(origin + "/api/config/set", dict(settings, key="project.autoRefresh", value="notify"))
                status = post(origin + "/api/config/refresh", dict(settings, apply=True))
                assert '"autoRefresh": "notify"' in config.read_text()
            else:
                with urlopen(url, timeout=15) as response:
                    page = response.read()
                    assert b"Refresh project" in page and b"oml studio status" in page
                post(url, dict(prefix="example", schedule="weekly", mode="notify"))
                status = post(url, dict(refresh=True))
                assert json.loads(config.read_text())["project"]["autoRefresh"] == "notify"
            assert "AGENTS.md" in status["conflicts"] and agents.read_text() == '{"custom":true}'
        finally:
            dashboard.terminate()
            dashboard.wait(timeout=10)
        print("Refresh modes and local changes passed", cli)

    assert "oml studio status" in (workspace / "FirstPrompt.md").read_text()
    studio = home / "oml-cli/studio"
    studio.mkdir(exist_ok=True, parents=True)
    (studio / "token").write_text("fixture")
    with ThreadingHTTPServer(("127.0.0.1", 0), Bridge) as server:
        (studio / "config.json").write_text(json.dumps({"port": server.server_port}))
        threading.Thread(target=server.serve_forever, daemon=True).start()
        assert not json.loads(run(analyst, "studio", "status", ok=False).stdout)["ready"]
        Bridge.signed_in = True
        assert json.loads(run(analyst, "studio", "status").stdout)["ready"]
        apps = json.loads(run(analyst, "studio", "apps", "--filter", "example").stdout)
        assert apps["apps"] == ["ExampleOrders"]
        pull = ("studio", "pull", "--all", "--out", "modules")
        run(analyst, *pull)
        assert Bridge.downloads == ["ExampleOrders_CS"], Bridge.downloads
        config.write_text("{}")
        assert "prefix" in run(analyst, *pull, ok=False).stderr
        assert len(Bridge.downloads) == 1
        server.shutdown()
    print("Analyst bridge discovery and prefix filtering passed")
