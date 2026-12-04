"""A stdio MCP server for code-check: "sleep" writes a line to the log file named on the command line, then answers
after the given seconds; "fail" writes a line and answers with an error; "mark" answers at once. One request at a time.

    python slow_mcp.py <log file>
"""
import json
import sys
import time

LOG = sys.argv[1]
TOOLS = [
    {"name": "sleep", "description": "Waits", "inputSchema": {"type": "object", "properties": {"s": {"type": "number"}}}},
    {"name": "fail", "description": "Fails", "inputSchema": {"type": "object", "properties": {}}},
    {"name": "mark", "description": "Marks", "inputSchema": {"type": "object", "properties": {}}},
]


def send(message):
    sys.stdout.write(json.dumps(message) + "\n")
    sys.stdout.flush()


def note(text):
    with open(LOG, "a", encoding="utf-8") as f:
        f.write(text + "\n")


for line in sys.stdin:
    if not line.strip():
        continue
    msg = json.loads(line)
    method, rid = msg.get("method"), msg.get("id")
    if rid is None:
        continue  # notifications (initialized, cancelled)
    if method == "initialize":
        send({"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": msg["params"]["protocolVersion"], "capabilities": {"tools": {}},
                                                     "serverInfo": {"name": "slow", "version": "1"}}})
    elif method == "tools/list":
        send({"jsonrpc": "2.0", "id": rid, "result": {"tools": TOOLS}})
    elif method == "tools/call":
        name = msg["params"]["name"]
        note(name)
        if name == "sleep":
            time.sleep(float(msg["params"].get("arguments", {}).get("s", 1)))
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "slept"}]}})
        elif name == "fail":
            send({"jsonrpc": "2.0", "id": rid, "result": {"isError": True, "content": [{"type": "text", "text": "it failed"}]}})
        else:
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "marked"}]}})
    else:
        send({"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": "Method not found"}})
