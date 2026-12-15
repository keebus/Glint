"""Stub OpenAI-compatible endpoint for Scripts/Test-ContextCompaction.ps1.

Scripts a deterministic tool-using run so compaction can be exercised
end-to-end without a real model:

- answers read_file tool calls for big1.txt, big2.txt, big3.txt in order
  (each file is ~29 KB of marker lines, created by the test script);
- answers a CONTEXT CHECKPOINT COMPACTION (summary) request with a fixed
  handoff summary;
- answers the first main request that contains the compaction summary
  with DONE_AFTER_COMPACT;
- anything else gets UNEXPECTED_NO_COMPACTION, so a run that fails to
  compact is visible in the output.

Modes (STUB_MODE):
  declared  GET /models[/<id>] advertises context_length 20000.
  overflow  GETs 404 (nothing declared) and main requests larger than
            ~75 KB of JSON are rejected with a context_length_exceeded
            error, exercising Glint's compact-and-retry-once recovery.

Every POST is logged as one JSON line to STUB_EVENTS (path from the env)
with marker-line counts, so the test script can assert exactly what was
summarized away and what stayed verbatim.
"""

import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

MODE = os.environ.get("STUB_MODE", "declared")   # declared | overflow
PORT = int(os.environ.get("STUB_PORT", "18741"))
EVENTS = os.environ.get("STUB_EVENTS", "events.jsonl")
MODEL = "stub-model"


def log_event(ev):
    with open(EVENTS, "a", encoding="utf-8") as f:
        f.write(json.dumps(ev) + "\n")


def body_text(req):
    parts = []
    for m in req.get("messages", []):
        c = m.get("content")
        if isinstance(c, str):
            parts.append(c)
        elif isinstance(c, list):
            for p in c:
                if isinstance(p, dict) and p.get("type") == "text":
                    parts.append(p.get("text", ""))
    return "\n".join(parts)


def sse_response(handler, content=None, tool=None):
    chunks = []
    if tool:
        delta = {"choices": [{"delta": {"tool_calls": [
            {"index": 0, "id": tool["id"], "type": "function",
             "function": {"name": tool["name"], "arguments": tool["arguments"]}}]}}]}
        chunks.append(delta)
    else:
        chunks.append({"choices": [{"delta": {"content": content or ""}}]})
    handler.send_response(200)
    handler.send_header("Content-Type", "text/event-stream")
    payload = ""
    for ch in chunks:
        payload += "data: " + json.dumps(ch) + "\n\n"
    payload += "data: [DONE]\n\n"
    handler.send_header("Content-Length", str(len(payload.encode())))
    handler.end_headers()
    handler.wfile.write(payload.encode())


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def do_GET(self):
        if MODE == "overflow":
            body = b'{"error":{"message":"not found"}}'
            self.send_response(404)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if self.path.startswith("/v1/models/"):
            body = json.dumps({"id": MODEL, "object": "model", "context_length": 20000}).encode()
        elif self.path == "/v1/models":
            body = json.dumps({"object": "list", "data": [{"id": MODEL, "context_length": 20000}]}).encode()
        else:
            body = b"{}"
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        n = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(n)
        req = json.loads(raw.decode())
        text = body_text(req)
        msgs = req.get("messages", [])
        tool_count = sum(1 for m in msgs if m.get("role") == "tool")
        ev = {
            "kind": "request",
            "chars": len(raw),
            "tools_in_request": bool(req.get("tools")),
            "tool_count": tool_count,
            "is_compaction": "CONTEXT CHECKPOINT COMPACTION" in text,
            "has_summary_prefix": "Context compacted:" in text,
            "bigone_lines": text.count("BIGONE-LINE"),
            "bigtwo_lines": text.count("BIGTWO-LINE"),
        }
        log_event(ev)

        if MODE == "overflow" and not ev["is_compaction"] and len(raw) > 75000:
            body = json.dumps({"error": {"code": "context_length_exceeded",
                "message": "This model's maximum context length is 18000 tokens; the request exceeds the context window"}}).encode()
            self.send_response(400)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            ev["kind"] = "rejected_overflow"
            log_event(ev)
            return

        if ev["is_compaction"]:
            sse_response(self, content="## Objective\nRead the three big marker files and report them.\n"
                                       "## Progress and decisions\nBIGONE file was read first, then BIGTWO.\n"
                                       "## Next steps and blockers\nReport the markers to the user.\n")
            return
        if ev["has_summary_prefix"]:
            sse_response(self, content="DONE_AFTER_COMPACT")
            return
        files = ["big1.txt", "big2.txt", "big3.txt"]
        if tool_count < 3:
            f = files[tool_count]
            sse_response(self, tool={"id": f"call_{tool_count + 1}", "name": "read_file",
                                     "arguments": json.dumps({"path": f})})
            return
        sse_response(self, content="UNEXPECTED_NO_COMPACTION")


if __name__ == "__main__":
    srv = ThreadingHTTPServer(("127.0.0.1", PORT), H)
    print(f"stub listening mode={MODE} port={PORT}", flush=True)
    srv.serve_forever()
