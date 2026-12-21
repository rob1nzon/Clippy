"""Integration smoke test. Uses temporary homes, dummy credentials and a loopback mock."""
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import tomllib

assets = Path(__file__).resolve().parents[1] / "Clippy/Agents"
key = "a" * 64 + "b" * 64


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        assert self.headers["Authorization"] == "Bearer " + key[:64]
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert data["session"] == "test" and data["state"] == "approval"
        nonce = self.headers["X-Clippy-Nonce"].encode()
        raw = json.dumps({"decision": "deny", "comment": "попробуй иначе"}).encode()
        self.send_response(200)
        mac = hmac.new(key[64:].encode(), nonce + raw, hashlib.sha256).hexdigest()
        self.send_header("X-Clippy-Signature", mac if self.server.sign else "invalid")
        self.end_headers()
        self.wfile.write(raw)


with tempfile.TemporaryDirectory() as temp, HTTPServer(("127.0.0.1", 0), Handler) as server:
    server.sign = True
    threading.Thread(target=server.serve_forever, daemon=True).start()
    home = Path(temp)
    env = dict(os.environ, HOME=temp, USERPROFILE=temp, CODEX_HOME=str(home / ".codex"), PYTHONUTF8="1")
    script = home / "bridge.py"
    script.write_text((assets / script.name).read_text().replace("19876", str(server.server_port)))
    for agent in ("codex", "jcode"):
        for _ in range(2):
            subprocess.run([sys.executable, "-I", script, "install", agent], input=key,
                           text=True, env=env, check=True)
    assert len(json.loads((home / ".codex/hooks.json").read_text())["hooks"]["PermissionRequest"]) == 1
    assert tomllib.loads((home / ".jcode/config.toml").read_text())["hooks"]["pre_tool_timeout_ms"] == 100000
    root = home / ".clippy-agents"
    request = json.dumps(dict(hook_event_name="PermissionRequest", session_id="test",
                              tool_name="Bash", tool_input={"command": "echo hello"}))

    def codex():
        return subprocess.check_output([sys.executable, "-I", root / "codex.py"], env=env,
                                       input=request, text=True)

    assert json.loads(codex())["hookSpecificOutput"]["decision"] == {"behavior": "deny", "message": "попробуй иначе"}
    result = subprocess.run([sys.executable, "-I", root / "jcode.py"], input=b"{}", capture_output=True,
                            env=dict(env, JCODE_HOOK_SESSION_ID="test", JCODE_HOOK_EVENT="pre_tool"))
    assert result.returncode == 2
    plugin = home / "plugin.mjs"
    plugin.write_text((assets / "opencode.mjs").read_text().replace("__CLIPPY_KEY__", key)
                      .replace("19876", str(server.server_port)))
    subprocess.run(["node", "--input-type=module", "-e", """
        import {Clippy} from './plugin.mjs'
        import assert from 'node:assert/strict'
        const request = Promise.withResolvers()
        const plugin = await Clippy({client:{_client:{post: async data => {
          request.resolve(data); return {data:true}
        }}}})
        await plugin.event({event:{type:'permission.asked',properties:{id:'req', sessionID:'test'}}})
        const data = await request.promise
        assert.equal(data.path.requestID,'req')
        assert.deepEqual(data.body, {reply:'reject',message:'попробуй иначе'})
    """], cwd=temp, check=True, timeout=8)
    server.sign = False
    assert not codex()
    server.shutdown()
    print("Agent bridge checks passed")
