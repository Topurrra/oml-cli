"""Compare repeated document reads in two self-contained builds, including Code Mode startup."""
import json
import os
from pathlib import Path
import statistics
import subprocess
import sys
import tempfile
import time
import zipfile


def document(marker):
    with zipfile.ZipFile("orders.docx", "w") as archive:
        archive.writestr("[Content_Types].xml", '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>')
        paragraphs = "".join(f"<w:p><w:r><w:t>Invoice {marker} {i}</w:t></w:r></w:p>" for i in range(500))
        archive.writestr("word/document.xml",
                         '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
                         f"<w:body>{paragraphs}</w:body></w:document>")


def repeated(exe):
    with subprocess.Popen([exe, "mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as proc:
        def read(marker):
            params = {"name": "read", "arguments": {"args": ["doc", "read", "orders.docx"]}}
            request = dict(jsonrpc="2.0", id=1, method="tools/call", params=params)
            print(json.dumps(request), file=proc.stdin, flush=True)
            reply = proc.stdout.readline()
            assert f"Invoice {marker} 499" in reply, reply[:200]

        try:
            document("A")
            read("A")
            times = []
            for _ in range(21):
                start = time.perf_counter()
                for _ in range(8):
                    read("A")
                times.append((time.perf_counter() - start) * 1000)
            old = os.stat("orders.docx")
            document("B")
            os.utime("orders.docx", ns=(old.st_atime_ns, old.st_mtime_ns))
            assert os.stat("orders.docx").st_size == old.st_size
            read("B")
            return statistics.median(times)
        finally:
            proc.stdin.close()


def program(exe):
    code = 'return [helpers.oml.read("doc","read","orders.docx")["markdown"][-20:] for i in range(8)]'
    start = time.perf_counter()
    raw = subprocess.check_output([exe, "code", "run", "-", "--json"], input=code, text=True, timeout=60)
    elapsed = (time.perf_counter() - start) * 1000
    answer = json.loads(raw)
    assert answer["status"] == "completed" and answer["stats"]["toolCalls"] == 8, raw[:250]
    assert len(answer["result"]) == 8 and all("Invoice B 499" in s for s in answer["result"])
    return elapsed


def main(old, new):
    builds = [Path(p).resolve() for p in (old, new)]
    base = Path.cwd()
    with tempfile.TemporaryDirectory() as folder:
        os.chdir(folder)
        try:
            for exe in builds:
                print(exe, "8 MCP reads (ms)", repeated(exe), flush=True)
                program(exe)
            times = [[], []]
            for i in [0, 1, 1, 0] * 5:
                times[i].append(program(builds[i]))
            for exe, samples in zip(builds, times):
                print(exe, "8 reads in one code run (ms)", statistics.median(samples), flush=True)
        finally:
            os.chdir(base)


if __name__ == "__main__":
    main(*sys.argv[1:])
