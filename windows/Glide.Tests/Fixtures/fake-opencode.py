"""A stand-in for `opencode serve` used by OpenCodeTests. Magic words in a prompt: TOOL asks for a permission
first; HANG never finishes; DIE exits."""
import base64, json, os, queue, sys, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

events, replies = queue.Queue(), queue.Queue()
SID = "ses_fake"


def emit(kind, **props):
    props["sessionID"] = SID
    events.put({"type": kind, "properties": props})


def run(text):
    emit("session.status", status={"type": "busy"})
    if "DIE" in text:
        sys.stderr.write("fake opencode crashed\n")
        sys.stderr.flush()
        os._exit(3)
    if "HANG" in text:
        return
    if "TOOL" in text:
        emit("permission.asked", id="per_1", permission="read")
        replies.get(timeout=10)
    emit("message.updated", info={"id": "msg_a", "role": "assistant"})
    emit("message.part.updated", part={"id": "p" + str(id(text)), "type": "text", "messageID": "msg_a", "text": ""})
    emit("message.part.delta", messageID="msg_a", partID="p" + str(id(text)), field="text", delta="done\n")
    emit("message.updated", info={"id": "msg_a" + str(id(text)), "role": "assistant", "finish": "stop",
                                  "time": {"completed": 2}, "tokens": {"input": 7, "output": 2, "cache": {"read": 1}}})
    emit("session.status", status={"type": "idle"})


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def authorized(self):
        expected = "Basic " + base64.b64encode(("opencode:" + os.environ["OPENCODE_SERVER_PASSWORD"]).encode()).decode()
        if self.headers.get("Authorization") == expected:
            return True
        self.send_response(401)
        self.end_headers()
        return False

    def do_GET(self):
        if not self.authorized():
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        while True:
            self.wfile.write(("data: " + json.dumps(events.get()) + "\n\n").encode())
            self.wfile.flush()

    def do_POST(self):
        if not self.authorized():
            return
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        if self.path.startswith("/permission/"):
            replies.put(body)
        out = json.dumps({"id": SID}).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(out)))
        self.end_headers()
        self.wfile.write(out)
        if self.path.endswith("/prompt_async"):
            text = body["parts"][-1]["text"]
            threading.Thread(target=run, args=(text,), daemon=True).start()


server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
server.daemon_threads = True
print("opencode server listening on http://127.0.0.1:%d" % server.server_address[1], flush=True)
server.serve_forever()
