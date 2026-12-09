"""Exercise the embedded helper with isolated synthetic credentials, optionally via wsl.exe."""
import argparse
import base64
import contextlib
import json
import os
from pathlib import Path
import selectors
import shlex
import socketserver
import struct
import subprocess
import tempfile
import threading

HELPER = (Path(__file__).resolve().parents[1] / "src" / "remote.py").read_bytes()


class CachedCodexHandler(socketserver.StreamRequestHandler):
    def handle(self):
        while self.rfile.readline() not in (b"\r\n", b""):
            pass
        self.wfile.write(b"HTTP/1.1 101 Switching Protocols\r\n\r\n")
        for _ in range(4):
            header = self.rfile.read(2)
            if not header or header[0] == 0x88:
                return
            size = header[1] & 0x7f
            if size == 126:
                size = struct.unpack("!H", self.rfile.read(2))[0]
            mask = self.rfile.read(4)
            frame = json.loads(bytes(v ^ mask[i % 4] for i, v in enumerate(self.rfile.read(size))))
            if frame["method"] == "initialized":
                continue
            result = {}
            if frame["method"] == "account/read":
                assert frame["params"]["refreshToken"] is False
                name = self.server.account_file.read_text()
                result = {"account": {"type": "chatgpt", "email": name + "@example.test"}, "userId": name,
                          "workspaceRouting": {"chatgptAccountId": "fixture-workspace"}}
            payload = json.dumps({"id": frame["id"], "result": result}).encode()
            length = bytes([len(payload)]) if len(payload) < 126 else b"\x7e" + struct.pack("!H", len(payload))
            self.wfile.write(b"\x81" + length + payload)


@contextlib.contextmanager
def cached_codex(home):
    socket_path = home / "app-server-control/app-server-control.sock"
    socket_path.parent.mkdir()
    with socketserver.UnixStreamServer(str(socket_path), CachedCodexHandler) as server:
        server.account_file = home / "cached-username"
        server.account_file.write_text("one")
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield
        finally:
            server.shutdown()
            thread.join()
    socket_path.unlink()


def fixture(name, access, second):
    claims = base64.urlsafe_b64encode(json.dumps({
        "email": name + "@example.test", "sub": name,
    }).encode()).decode().rstrip("=")
    return json.dumps({
        "auth_mode": "chatgpt", "last_refresh": f"2026-11-01T00:00:{second:02d}Z",
        "tokens": {
            "id_token": f"e30.{claims}.test", "account_id": "fixture-workspace",
            "access_token": access, "refresh_token": "fixture-refresh",
        },
    }).encode()


@contextlib.contextmanager
def session(home, wsl, ssh_alias=None, ssh_config=None):
    loader = f"import sys; exec(compile(sys.stdin.buffer.read({len(HELPER)}), '<codexswitch>', 'exec'))"
    env = [
        "env", f"CODEX_HOME={home}", f"PATH={home / 'bin'}:/usr/bin:/bin",
        "python3", "-u", "-c", loader,
    ]
    if ssh_alias:
        commands = ["ssh", "-T", "-F", str(ssh_config), "--", ssh_alias, shlex.join(env)]
    elif wsl:
        commands = ["wsl.exe", "--distribution", wsl, "--exec", "/bin/sh", "-lc", shlex.join(env)]
    else:
        commands = env
    process = subprocess.Popen(commands, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
    with selectors.DefaultSelector() as selector:
        selector.register(process.stdout, selectors.EVENT_READ)

        def receive():
            if not selector.select(timeout=8):
                raise RuntimeError("Timed out waiting for remote helper")
            line = process.stdout.readline()
            if not line:
                raise RuntimeError(process.stderr.read().decode(errors="replace"))
            assert line.startswith(b"CODEXSWITCH "), line
            return json.loads(line[len(b"CODEXSWITCH "):])

        def request(action, account=None):
            process.stdin.write(json.dumps({"action": action, "id": account}).encode() + b"\n")
            process.stdin.flush()
            result = receive()
            prompts = []
            while result["kind"] == "prompt":
                prompts.append(result)
                result = receive()
            return result, prompts

        try:
            process.stdin.write(HELPER)
            process.stdin.flush()
            assert receive()["kind"] == "ready"
            yield request
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
            process.stdout.close()
            process.stderr.close()


def check(wsl, ssh_alias, ssh_config):
    with tempfile.TemporaryDirectory(prefix="codexswitch-test-") as temp:
        home = Path(temp)
        live = home / "auth.json"
        one = fixture("one", "credential-one", 1)
        two = fixture("two", "credential-two", 2)
        refreshed = fixture("one", "credential-one-refreshed", 3)
        live.write_bytes(one)
        (home / "bin").mkdir()
        fake_codex = home / "bin/codex"
        fake_codex.write_text(
            '#!/bin/sh\n'
            'if [ "$1 $2 $3" = "app-server daemon version" ]; then\n'
            '    printf \'{"status":"running","socketPath":"%s/app-server-control/app-server-control.sock"}\\n\' "$CODEX_HOME"\n'
            '    exit 0\n'
            'fi\n'
            'if [ "$1 $2 $3" = "app-server daemon restart" ]; then\n'
            '    if [ -e "$CODEX_HOME/unmanaged" ]; then\n'
            '        echo "Error: app server is running but is not managed by codex app-server daemon" >&2\n'
            '        exit 1\n'
            '    fi\n'
            '    printf two > "$CODEX_HOME/cached-username"\n'
            '    exit 0\n'
            'fi\n'
            'printf "   \\033[34m%s\\033[0m\\n" "https://auth.openai.com/codex/device" "A1BC-D2EFG"\n'
            f'cp {shlex.quote(str(home / "mock-login.json"))} "$CODEX_HOME/auth.json"\n'
        )
        fake_codex.chmod(0o700)
        (home / "mock-login.json").write_bytes(two)
        with session(home, wsl, ssh_alias, ssh_config) as request:
            first = request("capture")[0]["value"]
            second_result, prompts = request("login")
            second = second_result["value"]
            assert [item["url"] for item in prompts if item.get("url")] == ["https://auth.openai.com/codex/device"]
            assert [item["code"] for item in prompts if item.get("code")] == ["A1BC-D2EFG"]
            assert live.read_bytes() == one and not list((home / "codexswitch-profiles").glob(".login-*"))
            assert request("prepare", second["id"])[0]["kind"] == "ok"
            with cached_codex(home):
                assert request("status")[0]["value"]["runtime"]["state"] == "matching"
                live.write_bytes(refreshed)
                assert request("activate", second["id"])[0]["value"] == second
                assert live.read_bytes() == two and live.stat().st_mode & 0o777 == 0o600
                state = request("status")[0]["value"]
                assert state["current"] == second
                assert state["runtime"] == {"state": "different", "email": "one@example.test"}
                assert request("restart-daemon", first["id"])[0]["kind"] == "error"
                unmanaged = home / "unmanaged"
                unmanaged.touch()
                failed = request("restart-daemon", second["id"])[0]
                assert failed["kind"] == "error" and "非托管" in failed["message"]
                assert live.read_bytes() == two
                unmanaged.unlink()
                state = request("restart-daemon", second["id"])[0]["value"]
                assert state["runtime"] == {"state": "matching", "email": "two@example.test"}
            assert request("activate", first["id"])[0]["value"] == first
            assert live.read_bytes() == refreshed
            result = request("status")[0]
            assert result["value"]["current"] == first
            assert "credential-" not in json.dumps(result) and "refresh_token" not in json.dumps(result)
            assert request("remove", second["id"])[0]["kind"] == "ok"
            assert request("prepare", second["id"])[0]["kind"] == "error"
        with session(home, wsl, ssh_alias, ssh_config) as request:
            status = request("status")[0]["value"]
            assert status["current"] == first and status["accounts"] == [first]
            assert status["authPath"] == str(live) and status["runtime"] == {"state": "not_running"}
            (home / "config.toml").write_text('cli_auth_credentials_store = "keyring"\n')
            assert request("prepare", first["id"])[0]["kind"] == "error"


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--wsl")
    parser.add_argument("--ssh-alias")
    parser.add_argument("--ssh-config", type=Path)
    args = parser.parse_args()
    if args.ssh_alias and not args.ssh_config:
        parser.error("--ssh-alias requires --ssh-config")
    check(args.wsl, args.ssh_alias, args.ssh_config)
    print("PASS: remote capture, independent login, prompts, switch, retention, reconnect and file-mode guard.")
