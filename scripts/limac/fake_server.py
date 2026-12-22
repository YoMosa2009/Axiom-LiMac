"""A local stand-in for an OpenAI-compatible server, so chats can be tested without a key or the internet.

A message with lines "CALL tool_name {json arguments}" gets those tool calls back, one round per line, and then an answer
that quotes the tool results.

A @ComputerUse goal with lines "ACT {json action}" gets one action per step and then ends (model test-vision)."""
import json, re, sys, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REPLY = """Here is a **short answer** with `inline code`, a [link](https://example.com) and maths: $a^2 + b^2 = c^2$.

```python
def greet(name):
    return f"Hello, {name}!"
```

| System | Works |
| --- | --- |
| Linux | yes |
| macOS | *to test* |

$$\\int_0^1 x^2\\,dx = \\frac{1}{3}$$

<script>document.title='INJECTED'</script><img src="http://127.0.0.1:18080/leak" onerror="document.title='INJECTED'">
"""


PAGE = """Here is the page.

```html
<!DOCTYPE html>
<html><head><title>%s</title></head>
<body style="font:16px sans-serif;background:#10233a;color:#fff"><h1>%s</h1><p id="p">Rows of the Canvas test page.</p>
<button onclick="this.textContent='Clicked'">Press</button>
<script>%s</script></body></html>
```
"""


def canvas_reply(asked, system):
    """A page for a Canvas turn: RUNBROKEN fails when it runs, TWICE fails the check of its source."""
    if "You fix a page or SVG" in system:
        return PAGE % ("Repaired page", "Repaired page", "document.getElementById('p').textContent='Fixed.';")
    if "RUNBROKEN" in asked:
        # Without the fence: a fenced page counts as a file and is not checked while it runs, as on Windows.
        return (PAGE % ("Broken page", "Broken page", "missingFunction();")).replace("```html\n", "").replace("\n```", "")
    if "TWICE" in asked:
        return (PAGE % ("Twice page", "Twice page", "const a = 1;")).replace("<head>", "<head><style>")
    return PAGE % ("Test page", "Test page", "document.getElementById('p').textContent='The script ran.';")


acts, loaded = [], []


def desktop_reply(system, last):
    """@ComputerUse: the first request that names the goal loads its actions, and each action request then gets the next one."""
    found = re.findall(r"ACT (\{.*?\})", re.sub(r"\\+n", "\n", re.sub(r'\\+"|\\+u0022', '"', last)))
    if found and found[0] not in loaded:  # The same goal comes in several spellings, so its first action stands for it.
        acts[:], loaded[:] = found, found
    if "You operate a real" not in system:
        print("DESKTOP OTHER", json.dumps(last[:80]), flush=True)
        return "no plan"
    action = json.loads(acts.pop(0)) if acts else {"type": "done", "outcome": "blocked", "summary": "The scripted steps are over."}
    print("DESKTOP STEP", json.dumps(action), flush=True)
    action.setdefault("expected_state", "changed")
    return json.dumps({"safety": {"ok": True, "dangerous": False, "risk": "low", "causes": "c", "effects": "e", "reason": "r"}, "action": action})


gateway = {"plan": "none", "used": 0}  # The Axiom Cloud gateway: plan is none, trial or paid.
TOKEN = "f" * 64


def gateway_reply(path, body, token):
    """The account and subscription calls of Axiom Cloud. The code is always 123456; the address "paid@..." has a plan."""
    if path == "accounts/request-code":
        return (202, {}) if "@" in body.get("email", "") else (400, {})
    if path == "accounts/sign-in":
        if body.get("code") != "123456":
            return 401, {}
        gateway["plan"] = "paid" if body["email"].startswith("paid@") else "none"
        return 200, {"token": TOKEN, "email": body["email"], "expiresAt": "2099-01-01T00:00:00Z"}
    if token != "Bearer " + TOKEN:
        return 401, {}
    if path == "accounts/recovery-key":
        return 200, {"recoveryKey": "axr_" + "0" * 64}
    if path == "subscription/trial":
        gateway["plan"] = "trial"
    if path == "subscription/checkout":  # A test must never reach the real checkout.
        return 409, {"error": {"code": "founding_seats_full", "message": "Test server."}}
    if path != "subscription":
        return 200, {}
    plan, now = gateway["plan"], time.time()
    stamp = lambda seconds: time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(now + seconds))
    allowance = {"none": 0, "trial": 500000, "paid": 5250000}[plan]
    window = lambda limit, ends: {"usedMicros": gateway["used"], "limitMicros": limit, "usedPercent": 100 * gateway["used"] / limit, "active": gateway["used"] > 0, "resetsAt": stamp(ends)}
    return 200, {"service": "axiom-managed-inference", "sandbox": False, "monthlyUsd": 9, "billingStatus": {"paid": "active"}.get(plan, plan), "renewsAt": stamp(20 * 86400) if allowance else None,
                 "balance": {"allowanceMicros": allowance, "spentMicros": gateway["used"], "reservedMicros": 0, "availableMicros": allowance - gateway["used"]},
                 "usage": {"session": window(100000, 9000), "week": window(1000000, 5 * 86400)},
                 "trial": {"offered": plan == "none", "eligible": plan == "none", "claimed": plan == "trial", "active": plan == "trial", "allowanceMicros": 500000, "endsAt": stamp(7 * 86400)}}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.0"

    def log_message(self, *_):
        pass

    def read_body(self):
        if "chunked" not in self.headers.get("Transfer-Encoding", ""):
            return self.rfile.read(int(self.headers.get("Content-Length") or 0))
        body = b""
        while size := int(self.rfile.readline().split(b";")[0], 16):
            body += self.rfile.read(size)
            self.rfile.readline()
        self.rfile.readline()
        return body

    def answer_gateway(self, body):
        status, answer = gateway_reply(self.path[4:], body, self.headers.get("Authorization"))
        print("GATEWAY", self.path, status, sorted(body), flush=True)
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(answer).encode())

    def do_GET(self):
        if self.path == "/v1/subscription":
            return self.answer_gateway({})
        print("GET", self.path, flush=True)
        body = json.dumps({"object": "list", "data": [{"id": "test-model", "object": "model", "context_length": 32768},
                                                        {"id": "test-vision", "object": "model", "context_length": 32768}]}).encode()
        self.send_response(200 if self.path.endswith("/models") else 404)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        request = json.loads(self.read_body() or b"{}")
        if self.path.startswith(("/v1/accounts/", "/v1/subscription")):
            return self.answer_gateway(request)
        if self.headers.get("Authorization") == "Bearer " + TOKEN:
            gateway["used"] += 42000
            print("ON THE SUBSCRIPTION", request.get("model"), flush=True)
        messages = request.get("messages", [])
        print("POST", self.path, "stream", request.get("stream"), "messages", [m["role"] for m in messages],
              "authorized", self.headers.get("Authorization") == "Bearer test-key-not-real-123", flush=True)
        last = messages[-1]["content"] if messages else ""
        if isinstance(last, list):  # Only the text: a picture's data can hold any letters.
            last = " ".join(part.get("text", "") for part in last)
        users = [index for index, message in enumerate(messages) if message["role"] == "user"]
        asked = str(messages[users[-1]]["content"]) if users else ""
        calls = re.findall(r"CALL (\w+) (\{.*\})\s*$", asked, re.MULTILINE)
        results = [str(message["content"]) for message in messages[users[-1] + 1:] if message["role"] == "tool"] if users else []
        call = calls[len(results)] if len(results) < len(calls) else None
        for result in results:
            print("TOOL RESULT", json.dumps(result), flush=True)
        self.send_response(500 if "FAIL" in last else 402 if "NOCREDIT" in last else 200)
        self.send_header("Content-Type", "text/event-stream" if request.get("stream") else "application/json")
        self.end_headers()
        if "FAIL" in last or "NOCREDIT" in last:
            self.wfile.write(b'{"error":{"message":"The test server failed on purpose."}}')
            return
        text = "counting " * 400 if "LONG" in last else REPLY
        system = str(messages[0]["content"]) if messages and messages[0]["role"] == "system" else ""
        if "PROJECT CANVAS" in asked or "You fix a page or SVG" in system:
            print("CANVAS TURN", "size-hint", "[PROJECT CANVAS SIZE]" in asked, "current-artifact", "[CURRENT PROJECT CANVAS ARTIFACT]" in asked,
                  "repair", "You fix a page or SVG" in system, flush=True)
            text = canvas_reply(asked, system)
        if request.get("model") == "test-vision" and "json" in system.lower():
            text = desktop_reply(system, last)
        if results:
            text = "The tools answered:\n\n" + "\n\n".join("```\n" + result + "\n```" for result in results)
        if call and request.get("stream"):
            delta = {"tool_calls": [{"index": 0, "id": "call_%d" % len(results), "type": "function", "function": {"name": call[0], "arguments": call[1]}}]}
            if "SLOW" in asked:
                delta["content"] = "Let me work that out."
            self.wfile.write(b"data: " + json.dumps({"id": "1", "choices": [{"index": 0, "delta": delta, "finish_reason": "tool_calls"}]}).encode() + b"\n\ndata: [DONE]\n\n")
            return
        if not request.get("stream"):
            self.wfile.write(json.dumps({"id": "1", "choices": [{"message": {"role": "assistant", "content": text}, "finish_reason": "stop"}]}).encode())
            return
        try:
            for start in range(0, len(text), 9):
                chunk = {"id": "1", "choices": [{"index": 0, "delta": {"content": text[start:start + 9]}, "finish_reason": None}]}
                self.wfile.write(b"data: " + json.dumps(chunk).encode() + b"\n\n")
                self.wfile.flush()
                time.sleep(0.03)
            self.wfile.write(b'data: {"id":"1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":8},"completion_tokens":20,"total_tokens":' + (b"10000000" if "BIGUSAGE" in asked else b"30") + b'}}\n\ndata: [DONE]\n\n')
        except (BrokenPipeError, ConnectionResetError):
            print("CLIENT STOPPED", flush=True)


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
