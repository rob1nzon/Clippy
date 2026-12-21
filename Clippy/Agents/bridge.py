"""Install with 'python bridge.py install <agent>' and credentials on stdin."""
import hashlib
import hmac
import http.client
import json
import os
from pathlib import Path
import secrets
import sys
import tempfile

HOME = Path.home()
ROOT = HOME / ".clippy-agents"


def write(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile("w", dir=path.parent, encoding="utf-8", delete=False) as f:
        f.write(text)
    os.replace(f.name, path)


def install(agent, key, script):
    ROOT.mkdir(mode=0o700, exist_ok=True)
    target = ROOT / (agent + ".py")
    command = ("python" if os.name == "nt" else "python3") + ' -I "' + target.as_posix() + '"'
    if agent == "codex":
        path = Path(os.environ.get("CODEX_HOME") or HOME / ".codex") / "hooks.json"
        doc = json.loads(path.read_text(encoding="utf-8-sig")) if path.exists() else {}
        hooks = doc.setdefault("hooks", {})
        for event in ("SessionStart", "UserPromptSubmit", "PermissionRequest", "Stop"):
            entries = hooks.setdefault(event, [])
            if not any(h.get("command") == command for e in entries for h in e["hooks"]):
                entries.append({"hooks": [{"type": "command", "command": command, "timeout": 100}]})
        config = json.dumps(doc, indent=2, ensure_ascii=False)
    elif agent == "jcode":
        import tomllib
        path = HOME / ".jcode/config.toml"
        config = path.read_text(encoding="utf-8-sig") if path.exists() else ""
        hooks = tomllib.loads(config).get("hooks", {})
        if hooks.get("pre_tool") != command:
            if "hooks" in tomllib.loads(config):
                raise ValueError("Existing [hooks] in .jcode/config.toml. See docs/agents.md")
            config += "\n[hooks]\npre_tool_timeout_ms = 100000\n"
            for event in ("session_start", "turn_start", "turn_end", "session_end", "pre_tool"):
                config += event + " = " + json.dumps(command) + "\n"
            tomllib.loads(config)
    else:
        raise ValueError(agent)
    if path.exists() and not path.with_suffix(".clippy-backup").exists():
        write(path.with_suffix(".clippy-backup"), path.read_text(encoding="utf-8-sig"))
    write(target.with_suffix(".key"), key)
    write(target, script)
    write(path, config)


def post(event, key):
    conn = http.client.HTTPConnection("127.0.0.1", 19876, timeout=95)
    nonce = secrets.token_hex(32)
    try:
        conn.request("POST", "/v1/events", json.dumps(event), {
            "Content-Type": "application/json", "Authorization": "Bearer " + key[:64],
            "X-Clippy-Nonce": nonce})
        response = conn.getresponse()
        raw = response.read(16384)
        signature = hmac.new(key[64:].encode(), nonce.encode() + raw, hashlib.sha256).hexdigest()
        if response.status == 200 and hmac.compare_digest(signature, response.getheader("X-Clippy-Signature", "")):
            return json.loads(raw)
    finally:
        conn.close()
    return {}


def run():
    path = Path(__file__)
    jcode = path.stem == "jcode"
    if jcode:
        env = os.environ
        kind = env["JCODE_HOOK_EVENT"]
        session = env["JCODE_HOOK_SESSION_ID"]
        directory = env.get("JCODE_HOOK_CWD", os.getcwd())
        tool = env.get("JCODE_HOOK_TOOL_NAME", "")
        args = json.load(sys.stdin) if kind == "pre_tool" else None
    else:
        data = json.loads(sys.stdin.buffer.read())
        kind, session = data["hook_event_name"], data["session_id"]
        directory = data.get("cwd")
        tool, args = data.get("tool_name", ""), data.get("tool_input")
    state = {"PermissionRequest": "approval", "pre_tool": "approval", "turn_start": "running",
             "UserPromptSubmit": "running", "Stop": "done", "turn_end": "done",
             "session_end": "done"}.get(kind, "idle")
    text = tool + "\n" + json.dumps(args, ensure_ascii=False, indent=2) if state == "approval" else kind
    answer = post(dict(session=session, directory=directory, state=state, text=text),
                  path.with_suffix(".key").read_text().strip())
    choice = answer.get("decision")
    if choice not in ("allow", "deny") or state != "approval":
        return
    if jcode:
        if choice == "deny":
            print(answer.get("comment") or "Denied by user", file=sys.stderr)
            sys.exit(2)
    else:
        decision = {"behavior": choice}
        if choice == "deny" and answer.get("comment"):
            decision["message"] = answer["comment"]
        print(json.dumps({"hookSpecificOutput": {"hookEventName": kind, "decision": decision}}))


if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "install":
        install(sys.argv[2], sys.stdin.readline().strip(), Path(__file__).read_text(encoding="utf-8"))
    else:
        try:
            run()
        except (OSError, ValueError, KeyError, http.client.HTTPException):
            pass  # Leave the agent's own approval flow intact.
