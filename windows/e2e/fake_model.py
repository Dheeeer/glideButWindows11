"""A scripted stand-in for an OpenAI-compatible model, for the end-to-end test. Each request gets the next reply."""
import json, re, sys
from http.server import BaseHTTPRequestHandler, HTTPServer

port, script_path, log_path = int(sys.argv[1]), sys.argv[2], sys.argv[3]
replies = json.load(open(script_path, encoding="utf-8"))
step = 0
seen = ""  # every screen so far: a later one may list only what changed

class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def do_GET(self):
        body = b'{"data":[{"id":"scripted"}]}'
        self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def do_POST(self):
        global step, seen
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        last = request["messages"][-1]["content"]
        text = last if isinstance(last, str) else "\n".join(p.get("text", "[image]") for p in last)
        seen += text
        reply = replies[min(step, len(replies) - 1)]
        step += 1
        # {id:some label} becomes the element id the screen gives that label.
        def find(m):
            hits = re.findall(r"#(\d+) [\w-]+ \"[^\"]*" + m.group(1) + r"[^\"]*\"", text, re.I)[:1] or re.findall(r"#(\d+) [\w-]+ \"[^\"]*" + m.group(1) + r"[^\"]*\"", seen, re.I)[-1:]
            return hits[0] if hits else "0"
        reply = re.sub(r"\{id:([^}]+)\}", find, reply)
        with open(log_path, "a", encoding="utf-8") as f:
            f.write(f"===== request {step}\n{text}\n----- reply\n{reply}\n\n")
        self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.send_header("Connection", "close"); self.end_headers()
        for piece in re.findall(r".{1,7}", reply, re.S):
            self.wfile.write(f'data: {json.dumps({"choices": [{"index": 0, "delta": {"content": piece}}]})}\n\n'.encode())
        self.wfile.write(b'data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}\n\ndata: [DONE]\n\n')
        self.close_connection = True

HTTPServer(("127.0.0.1", port), Handler).serve_forever()
