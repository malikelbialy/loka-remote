"""A small stand-in for the Firebase Realtime Database REST API, for tests only.

Supports GET (plus text/event-stream streaming), PUT, POST (push ids), PATCH, DELETE
and {".sv": "timestamp"}. Usage: python mock_firebase.py PORT
"""
import json
import queue
import random
import string
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

tree = {}
lock = threading.Lock()
listeners = []  # (path parts, queue)
PUSH_CHARS = "-0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz"
last_push = [0, 0]


def push_id():
    now = int(time.time() * 1000)
    last_push[1] = last_push[1] + 1 if now == last_push[0] else 0
    last_push[0] = now
    stamp = ""
    for _ in range(8):
        stamp = PUSH_CHARS[now % 64] + stamp
        now //= 64
    return stamp + "%04d" % last_push[1] + "".join(random.choice(string.ascii_letters) for _ in range(8))


def parts(path):
    path = path.split("?")[0]
    if path.endswith(".json"):
        path = path[:-5]
    return [p for p in path.split("/") if p]


def resolve(value):
    if isinstance(value, dict):
        if value == {".sv": "timestamp"}:
            return int(time.time() * 1000)
        return {k: resolve(v) for k, v in value.items() if v is not None}
    return value


def get(p):
    node = tree
    for k in p:
        if not isinstance(node, dict) or k not in node:
            return None
        node = node[k]
    return node


def set_(p, value):
    global tree
    if not p:
        tree = value if isinstance(value, dict) else {}
        return
    node = tree
    for k in p[:-1]:
        if not isinstance(node.get(k), dict):
            node[k] = {}
        node = node[k]
    if value is None or value == {}:
        node.pop(p[-1], None)
    else:
        node[p[-1]] = value
    prune(tree)


def prune(node):
    """Firebase never keeps empty objects."""
    for k in list(node):
        if isinstance(node[k], dict):
            prune(node[k])
            if not node[k]:
                del node[k]


def notify(p, value, event="put"):
    for lp, q in list(listeners):
        if p[:len(lp)] == lp:
            rel = "/" + "/".join(p[len(lp):])
            q.put((event, {"path": rel, "data": value}))
        elif lp[:len(p)] == p:
            q.put(("put", {"path": "/", "data": get(lp)}))


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def cors(self):
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET,PUT,POST,PATCH,DELETE,OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type")

    def reply(self, value, code=200):
        body = json.dumps(value).encode()
        self.send_response(code)
        self.cors()
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)
        return json.loads(self.rfile.read(n) or b"null")

    def do_OPTIONS(self):
        self.send_response(200)
        self.cors()
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self):
        p = parts(self.path)
        if "text/event-stream" not in (self.headers.get("Accept") or ""):
            with lock:
                return self.reply(get(p))
        q = queue.Queue()
        with lock:
            listeners.append((p, q))
            q.put(("put", {"path": "/", "data": get(p)}))
        self.send_response(200)
        self.cors()
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()
        try:
            while True:
                try:
                    event, data = q.get(timeout=20)
                    chunk = "event: %s\ndata: %s\n\n" % (event, json.dumps(data))
                except queue.Empty:
                    chunk = "event: keep-alive\ndata: null\n\n"
                self.wfile.write(chunk.encode())
                self.wfile.flush()
        except OSError:
            pass
        finally:
            with lock:
                listeners.remove((p, q))

    def do_PUT(self):
        p, value = parts(self.path), resolve(self.body())
        with lock:
            set_(p, value)
            notify(p, value)
        self.reply(value)

    def do_POST(self):
        p, value = parts(self.path), resolve(self.body())
        name = push_id()
        with lock:
            set_(p + [name], value)
            notify(p + [name], value)
        self.reply({"name": name})

    def do_PATCH(self):
        p, value = parts(self.path), self.body()
        with lock:
            for k, v in value.items():
                set_(p + k.split("/"), resolve(v))
            notify(p, {k: resolve(v) for k, v in value.items()}, "patch")
        self.reply(value)

    def do_DELETE(self):
        p = parts(self.path)
        with lock:
            set_(p, None)
            notify(p, None)
        self.reply(None)


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 9100
    ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
