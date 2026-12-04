"""Build the real add-in and exercise its .NET client against local HTTP fixtures."""
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import tempfile
import threading

events = []
requests = []
offline = threading.Event()


class Mock(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, body):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body.encode())

    def do_GET(self):
        if self.path == "/offline":
            self.reply("yes" if offline.is_set() else "no")
            return
        self.reply("ready" if len(events) >= 3 else "waiting")

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path == "/api/v1/events/revitgad":
            if not offline.is_set():
                offline.set()
                self.send_error(503)
                return
            events.extend(body["events"])
            self.reply(json.dumps({"accepted": len(body["events"])}))
            return
        assert self.path == "/v1/chat/completions"
        requests.append(body)
        if len(requests) == 1:
            msg = {"role": "assistant", "tool_calls": [{"id": "test-call", "type": "function",
                   "function": {"name": "get_selection", "arguments": "{}"}}]}
        else:
            assert body["messages"][-1]["role"] == "tool"
            msg = {"role": "assistant", "content": "Selected 0 elements"}
        self.reply(json.dumps({"model": "gpt-5-mini", "choices": [{"message": msg, "finish_reason": "tool_calls" if len(requests)==1 else "stop"}],
                               "usage": {"prompt_tokens": 25, "completion_tokens": 7}}))


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, ThreadingHTTPServer(("127.0.0.1",0), Mock) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            subprocess.run(["dotnet", "run", "--project", str(Path(__file__).parent / "Regression/RevitGAD.Regression.csproj"),
                            "-c", "Release", "--", f"http://127.0.0.1:{server.server_port}"], check=True,
                           env={**os.environ, "REVITGAD_HOME": home, "OPENAI_API_KEY": "", "ANTHROPIC_API_KEY": ""})
        finally:
            server.shutdown()
        assert len(requests) == 2 and len(events) == 3, (len(requests),len(events))
        assert all(e["plugin"] == "revitgad" and e["event_id"] for e in events)
        assert len({e["install_id"] for e in events}) == 1
        assert {e["type"] for e in events} == {"session", "turn"}
        assert any(e.get("api_calls")==2 and e["output_tokens"]==14 and e["cost_usd"]>0 for e in events)
        assert any(e.get("error")=="InvalidOperationException" for e in events)
        assert not any(word in json.dumps(events) for word in ("synthetic prompt","local-qa-key","Synthetic project","OptOutFailure"))
        print("PASS family wire format, API cost, error classes, content exclusion and opt-out")

