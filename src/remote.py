"""CodexSwitch helper. This process only sends metadata and login prompts to Windows."""
import base64
import contextlib
import datetime
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import selectors
import shutil
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import time
import tomllib

os.umask(0o077)
HOME = Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex").expanduser().absolute()
LIVE = HOME / "auth.json"
VAULT = HOME / "codexswitch-profiles"
DAEMON_SOCKET = HOME / "app-server-control" / "app-server-control.sock"


class UserError(Exception):
    pass


def identity(raw):
    try:
        data = json.loads(raw)
        if data.get("auth_mode") not in (None, "chatgpt"):
            raise ValueError()
        tokens = data["tokens"]
        if not all(isinstance(tokens.get(key), str) and tokens[key]
                   for key in ("id_token", "access_token", "refresh_token")):
            raise ValueError()
        payload = tokens["id_token"].split(".")[1]
        claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
        auth = claims.get("https://api.openai.com/auth") or {}
        email = claims.get("email")
        user = (auth.get("chatgpt_user_id") or auth.get("user_id") or claims.get("sub")
                or (email.lower() if email else None))
        workspace = tokens.get("account_id") or auth.get("chatgpt_account_id")
        if not isinstance(user, str) or not user or not isinstance(workspace, str) or not workspace:
            raise ValueError()
        key = hashlib.sha256((user + "\n" + workspace).encode()).hexdigest()
        return {"id": key, "email": email or "ChatGPT", "workspace": workspace}
    except (ValueError, TypeError, KeyError, IndexError, AttributeError, UnicodeError):
        raise UserError("该登录文件不是可识别的 ChatGPT 账号凭据。") from None


def read_private(path):
    if path.is_symlink():
        raise UserError("凭据文件为符号链接，请先核对目标 Codex 目录。")
    try:
        return path.read_bytes()
    except FileNotFoundError:
        return None


def atomic_write(path, raw):
    fd, name = tempfile.mkstemp(prefix=".codexswitch-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(raw)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(name, path)
    finally:
        Path(name).unlink(missing_ok=True)


def checked_config():
    for path in (Path("/etc/codex/requirements.toml"), HOME / "config.toml", HOME / "requirements.toml"):
        try:
            with path.open("rb") as handle:
                config = tomllib.load(handle)
        except FileNotFoundError:
            continue
        except tomllib.TOMLDecodeError:
            raise UserError("Codex 配置无法解析。") from None
        if config.get("cli_auth_credentials_store", "file") != "file":
            raise UserError("远端账号未使用文件存储（file），无法切换。")
        allowed = config.get("allowed_login_methods")
        if config.get("forced_login_method") == "api" or (isinstance(allowed, list) and "chatgpt" not in allowed):
            raise UserError("这个 Codex 环境不允许 ChatGPT 登录。")


def ensure_vault():
    if VAULT.is_symlink():
        raise UserError("远端账号目录为符号链接。")
    VAULT.mkdir(mode=0o700, parents=True, exist_ok=True)
    if VAULT.stat().st_uid != os.getuid():
        raise UserError("远端账号目录不属于当前 Linux 用户。")
    VAULT.chmod(0o700)


@contextlib.contextmanager
def mutation():
    ensure_vault()
    fd = os.open(VAULT / ".lock", os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "wb") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise UserError("这个环境正在进行另一项账号操作。") from None
        yield


def profile(key):
    if not isinstance(key, str) or not re.fullmatch("[0-9a-f]{64}", key):
        raise UserError("请选择一个有效的目标账号。")
    return VAULT / (key + ".json")


def refreshed(raw):
    try:
        return datetime.datetime.fromisoformat(json.loads(raw)["last_refresh"].replace("Z", "+00:00"))
    except (KeyError, TypeError, ValueError, AttributeError):
        return None


def save(raw):
    account = identity(raw)
    path = profile(account["id"])
    existing = read_private(path)
    if existing:
        previous, incoming = refreshed(existing), refreshed(raw)
        if previous and incoming and previous.tzinfo and incoming.tzinfo and previous > incoming:
            return account
    atomic_write(path, raw)
    return account


def stored(key):
    raw = read_private(profile(key))
    if raw is None or identity(raw)["id"] != key:
        raise UserError("这个环境没有目标账号，请先在此环境单独登录。")
    return raw


@contextlib.contextmanager
def daemon_connection():
    """Open a session to the existing Codex server's Unix-domain WebSocket."""
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
        connection.settimeout(2)
        connection.connect(str(DAEMON_SOCKET))
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        connection.sendall((
            "GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
        ).encode("ascii"))
        with connection.makefile("rb") as reader:
            status = reader.readline(4096).split()
            if status[:2] != [b"HTTP/1.1", b"101"]:
                raise OSError("Codex socket did not accept the WebSocket connection")
            for _ in range(32):
                if reader.readline(4096) == b"\r\n":
                    break
            else:
                raise OSError("Invalid Codex socket headers")

            def send_frame(opcode, payload):
                length = len(payload)
                if length < 126:
                    header = bytes((0x80 | opcode, 0x80 | length))
                else:
                    header = bytes((0x80 | opcode, 0xFE)) + struct.pack("!H", length)
                mask = os.urandom(4)
                connection.sendall(header + mask + bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload)))

            def send(frame):
                send_frame(1, json.dumps(frame).encode())

            def response(request_id):
                for _ in range(24):
                    flags, size = reader.read(2)
                    if size & 0x80 or not flags & 0x80:
                        raise OSError("Unexpected Codex socket frame")
                    if size == 126:
                        size = struct.unpack("!H", reader.read(2))[0]
                    elif size == 127:
                        size = struct.unpack("!Q", reader.read(8))[0]
                    if size > 1024 * 1024:
                        raise OSError("Codex socket frame exceeds the read limit")
                    payload = reader.read(size)
                    opcode = flags & 0x0F
                    if opcode == 9:
                        send_frame(10, payload)
                    elif opcode == 8:
                        break
                    elif opcode == 1:
                        frame = json.loads(payload)
                        if frame.get("id") == request_id:
                            if "result" not in frame:
                                raise OSError("Codex socket request was rejected")
                            return frame["result"]
                raise OSError("Codex socket did not return an account response")

            def request(request_id, method, params=None):
                frame = {"id": request_id, "method": method}
                if params is not None:
                    frame["params"] = params
                send(frame)
                return response(request_id)

            request(1, "initialize", {
                "clientInfo": {"name": "codexswitch", "version": "0.1.0"},
            })
            send({"method": "initialized"})
            try:
                yield connection, request
            finally:
                with contextlib.suppress(OSError):
                    send_frame(8, struct.pack("!H", 1000))


def runtime_status(current):
    if not DAEMON_SOCKET.is_socket():
        return {"state": "not_running"}
    try:
        with daemon_connection() as (_, request):
            result = request(2, "account/read", {"refreshToken": False})
    except (FileNotFoundError, ConnectionRefusedError):
        return {"state": "not_running"}
    except (OSError, ValueError, TypeError, AttributeError, struct.error):
        return {"state": "unverified"}
    if not isinstance(result, dict):
        return {"state": "unverified"}
    account = result.get("account")
    if not account or account.get("type") != "chatgpt":
        return {"state": "different" if current or account else "matching"}
    email = account.get("email")
    workspace = (result.get("workspaceRouting") or {}).get("chatgptAccountId")
    user = result.get("userId")
    if not current:
        state = "different"
    elif user and workspace:
        runtime_id = hashlib.sha256((user + "\n" + workspace).encode()).hexdigest()
        state = "matching" if runtime_id == current["id"] else "different"
    elif email and email.casefold() != current["email"].casefold():
        state = "different"
    else:
        state = "unverified"
    return {"state": state, "email": email}


def summary():
    active = read_private(LIVE)
    if VAULT.is_symlink():
        raise UserError("远端账号目录为符号链接。")
    accounts = []
    for path in sorted(VAULT.glob("*.json")):
        raw = read_private(path)
        if raw is not None:
            account = identity(raw)
            if path.stem != account["id"]:
                raise UserError("远端账号档案与身份不匹配。")
            accounts.append(account)
    current = identity(active) if active is not None else None
    return {"current": current, "accounts": accounts, "authPath": str(LIVE), "runtime": runtime_status(current)}


def read_switch_target(key):
    active = read_private(LIVE)
    account = identity(active) if active is not None else None
    if account is None or account["id"] != key:
        raise UserError("远端磁盘账号已变化，请重新读取后再操作。")
    return account


def verify_desktop_peer(connection):
    pid, uid, _ = struct.unpack("3i", connection.getsockopt(
        socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i")))
    if pid <= 1 or uid != os.geteuid():
        raise UserError("非托管后台的进程归属无法核实。")
    pidfd = os.pidfd_open(pid)
    try:
        process = Path("/proc") / str(pid)
        executable = Path(os.readlink(process / "exe")).name.removesuffix(" (deleted)")
        args = (process / "cmdline").read_bytes().split(b"\0")
        env = dict(entry.split(b"=", 1) for entry in
                   (process / "environ").read_bytes().split(b"\0") if b"=" in entry)
        user_home = os.fsdecode(env.get(b"HOME", b""))
        codex_home = os.fsdecode(env[b"CODEX_HOME"]) if env.get(b"CODEX_HOME") else (
            str(Path(user_home) / ".codex") if user_home else "")
        if (executable != "codex" or b"app-server" not in args or
                not env.get(b"CODEX_REMOTE_PAYLOAD") or not codex_home or Path(codex_home).resolve() != HOME.resolve()):
            raise UserError("无法确认这个非托管后台由 Desktop SSH 启动并使用当前 Codex 目录。")
        return pidfd
    except BaseException:
        os.close(pidfd)
        raise


def stop_desktop_server(key):
    if not all((hasattr(os, "pidfd_open"), hasattr(signal, "pidfd_send_signal"), hasattr(socket, "SO_PEERCRED"))):
        raise UserError("远端系统无法安全定位并停止这个非托管后台。")
    try:
        with daemon_connection() as (connection, request):
            pidfd = verify_desktop_peer(connection)
            try:
                loaded = request(2, "thread/loaded/list", {})
                thread_ids = loaded["data"]
                if not isinstance(thread_ids, list) or loaded.get("nextCursor"):
                    raise UserError("无法完整核对远端任务状态。")
                for request_id, thread_id in enumerate(thread_ids, start=3):
                    thread = request(request_id, "thread/read", {"threadId": thread_id, "includeTurns": False})
                    status = thread["thread"]["status"]["type"]
                    if status not in ("idle", "notLoaded", "systemError"):
                        raise UserError("远端 Codex 仍有活动任务或在等待输入。请等任务结束再重启。")
                read_switch_target(key)
                signal.pidfd_send_signal(pidfd, signal.SIGTERM)
                with selectors.DefaultSelector() as wait:
                    wait.register(pidfd, selectors.EVENT_READ)
                    if not wait.select(12):
                        raise UserError("Desktop SSH 旧后台仍未退出。请重新读取远端账号确认。")
            finally:
                os.close(pidfd)
    except (OSError, ValueError, TypeError, KeyError, AttributeError, struct.error):
        raise UserError("无法安全停止 Desktop SSH 非托管后台。请重新读取远端账号确认。") from None
    return summary()


def restart_daemon(key):
    if runtime_status(read_switch_target(key))["state"] in ("not_running", "matching"):
        return summary()
    executable = find_codex()
    stage = "检查"
    try:
        command = [executable, "app-server", "daemon"]
        version = subprocess.run(command + ["version"], capture_output=True, check=True, timeout=5)
        info = json.loads(version.stdout)
        daemon_path = info.get("socketPath")
        if info.get("status") != "running" or not daemon_path or Path(daemon_path).resolve() != DAEMON_SOCKET.resolve():
            raise UserError("无法确认这个后台正在使用当前 Codex 目录的控制套接字。")
        stage = "重启"
        # The official command can wait up to 300 s for graceful shutdown, plus startup time.
        subprocess.run(command + ["restart"], capture_output=True, check=True, timeout=400)
    except subprocess.CalledProcessError as error:
        if b"app server is running but is not managed by codex app-server daemon" in (error.stderr or b""):
            return stop_desktop_server(key)
        raise UserError(f"Codex 后台{stage}命令失败（退出码 {error.returncode}）。") from None
    except subprocess.TimeoutExpired:
        raise UserError(f"Codex 后台{stage}超时。请重新读取账号确认状态。") from None
    except OSError:
        raise UserError(f"无法启动 Codex 后台{stage}命令。") from None
    except (ValueError, TypeError, AttributeError):
        raise UserError("Codex 返回的后台状态无法解析。") from None
    return summary()


def emit(kind, **fields):
    print("CODEXSWITCH " + json.dumps({"kind": kind, **fields}, ensure_ascii=True), flush=True)


def forward_login_prompt(raw):
    line = re.sub(r"\x1b\[[0-9;]*[a-zA-Z]", "", raw.decode("utf-8", "replace"))
    url = re.search(r"https://auth\.openai\.com/codex/device", line)
    code = re.search(r"\b[A-Z0-9]{4,8}-[A-Z0-9]{4,8}\b", line)
    if url or code:
        emit("prompt", url=url.group() if url else None, code=code.group() if code else None)


def wait_for_login(process):
    deadline = time.monotonic() + 15 * 60
    pending = b""
    with selectors.DefaultSelector() as io:
        io.register(process.stdout, selectors.EVENT_READ)
        io.register(sys.stdin, selectors.EVENT_READ)
        while True:
            events = io.select(max(0, deadline - time.monotonic()))
            if not events:
                raise UserError("设备码登录已超时。")
            for key, _ in events:
                if key.fileobj is sys.stdin:
                    raise UserError("设备码登录连接已关闭。")
                data = os.read(process.stdout.fileno(), 4096)
                if not data:
                    forward_login_prompt(pending)
                    return
                *lines, pending = (pending + data).split(b"\n")
                for line in lines:
                    forward_login_prompt(line)


def find_codex():
    executable = shutil.which("codex")
    if not executable:
        fallback = Path.home() / ".local/bin/codex"
        executable = str(fallback) if fallback.is_file() else None
    if not executable:
        raise UserError("远端登录环境找不到 codex。请安装 Codex CLI 并将其加入 PATH。")
    return executable


def login():
    executable = find_codex()
    with tempfile.TemporaryDirectory(prefix=".login-", dir=VAULT) as directory:
        env = {**os.environ, "CODEX_HOME": directory, "NO_COLOR": "1", "TERM": "dumb"}
        for key in ("OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN"):
            env.pop(key, None)
        with subprocess.Popen(
            [executable, "login", "--device-auth", "-c", 'cli_auth_credentials_store="file"'],
            env=env, cwd=directory, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
        ) as process:
            try:
                wait_for_login(process)
            finally:
                if sys.exc_info()[0] and process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=2)
                    except subprocess.TimeoutExpired:
                        process.kill()
            if process.wait():
                raise UserError("设备码登录失败或已取消。请检查此账号是否启用了设备码登录。")
        raw = read_private(Path(directory) / "auth.json")
        if not raw:
            raise UserError("登录完成，但 Codex 没有生成文件凭据。")
        return save(raw)


def handle(request):
    action, key = request.get("action"), request.get("id")
    checked_config()
    if action == "status":
        return summary()
    if action == "prepare":
        stored(key)
        active = read_private(LIVE)
        if active is not None:
            identity(active)
        return None
    if action not in ("capture", "activate", "login", "remove", "restart-daemon"):
        raise UserError("未知账号操作。")
    with mutation():
        if action == "login":
            return login()
        if action == "restart-daemon":
            return restart_daemon(key)
        if action == "remove":
            stored(key)
            profile(key).unlink()
            return None
        active = read_private(LIVE)
        if action == "capture":
            if active is None:
                raise UserError("该环境没有当前登录。")
            return save(active)
        stored(key)
        if active is not None:
            save(active)
        raw = stored(key)
        if raw != active:
            atomic_write(LIVE, raw)
        verified = read_private(LIVE)
        if verified is None or identity(verified)["id"] != key:
            raise UserError("写入后无法核验目标账号。")
        return identity(verified)


if __name__ == "__main__":
    emit("ready")
    for line in sys.stdin:
        try:
            emit("ok", value=handle(json.loads(line)))
        except UserError as error:
            emit("error", message=str(error))
        except (OSError, ValueError, TypeError):
            emit("error", message="远端操作失败。请检查 Python、Codex 目录和文件权限。")
