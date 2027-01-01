"""Private Windows loopback fixture supervisor, driven over inherited pipes."""
import contextlib
from datetime import datetime, timedelta
import http.server
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import socket
import subprocess
import sys
import threading
import time
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PIN = "19b298db1d7e47f5532ddcea6051c2e9e3f2988d"
MYSQL_IMAGE = "sha256:0de4015d5b1f0fa462e43b48c29f8f66eacdd16d11e07aedf3b13533adadd504"
HOST = "127.0.0.1"
OS_ENV = {k: os.environ[k] for k in ("PATH", "SystemRoot", "WINDIR", "USERPROFILE",
                                      "LOCALAPPDATA", "APPDATA", "ProgramFiles") if k in os.environ}


def require(condition):
    if not condition:
        raise RuntimeError("Fixture invariant failed")


def run(command, *, timeout=10, env=OS_ENV, cwd=ROOT, check=True):
    return subprocess.run(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, check=check, timeout=timeout).stdout


def docker(*args, **kwargs):
    return run(["docker", "--context", "default", *args], **kwargs).decode().strip()


def wait_for(predicate, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.35)
    raise TimeoutError("Fixture readiness expired")


def stop(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(5)


def owns_listener(process, port):
    if process.poll() is not None:
        raise RuntimeError("Pinned Go process stopped")
    endpoint = f"{HOST}:{port}"
    for row in run(["netstat", "-ano", "-p", "tcp"]).decode(errors="replace").splitlines():
        fields = row.split()
        # A listener's remote address is the wildcard, irrespective of Windows display language.
        if len(fields) == 5 and fields[0] == "TCP" and fields[1:3] == [endpoint, "0.0.0.0:0"]:
            require(fields[-1] == str(process.pid))
            return True
    return False


class Embedding(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        size = int(self.headers.get("Content-Length", 0))
        if not (0 < size <= 4096 and self.path == "/embeddings" and
                self.headers.get("Authorization") == "Bearer " + self.server.key):
            self.send_error(400)
            return
        request = json.loads(self.rfile.read(size))
        if request.get("input") != ["health check"]:
            self.send_error(400)
            return
        self.server.calls += 1
        number = self.server.calls
        body = (json.dumps({"data": [{"embedding": [0.1] * 1536}]}).encode()
                if number % 2 else b'{"error":"fixture unavailable"}')
        self.send_response(200 if number % 2 else 503)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


def prepare_go(scratch):
    archive = scratch / "reference.zip"
    run(["git", "archive", "--format=zip", "-o", str(archive), PIN, "backend"], timeout=20)
    with zipfile.ZipFile(archive) as zipped:
        zipped.extractall(scratch)
    archive.unlink()
    isolated = scratch / "run"
    isolated.mkdir()
    exe = isolated / "reference.exe"
    env = dict(OS_ENV, GOWORK="off", GOENV="off", GOTOOLCHAIN="local",
               GOFLAGS="-mod=readonly", CGO_ENABLED="0", TMP=str(scratch), TEMP=str(scratch))
    if os.environ.get("GOPROXY"):
        env["GOPROXY"] = os.environ["GOPROXY"]
    run(["go", "build", "-o", str(exe), "."], cwd=scratch / "backend", env=env, timeout=115)
    return exe


def supervise(config, commands):
    require(os.name == "nt" and config["commit"] == PIN)
    phase = "local Docker / timezone"
    try:
        require(docker("context", "inspect", "default", "--format",
                       "{{.Endpoints.docker.Host}}") == "npipe:////./pipe/docker_engine")
        require(datetime.now().astimezone().utcoffset() == timedelta(hours=8))
        require(docker("image", "inspect", MYSQL_IMAGE, "--format", "{{.Id}}") == MYSQL_IMAGE)
        nonce = secrets.token_hex(8)
        scratch = ROOT / (".identity-run-" + nonce)
        name = "aics-identity-" + nonce
        database = "identity_" + nonce
        with contextlib.ExitStack() as stack:
            scratch.mkdir()
            stack.callback(shutil.rmtree, scratch)
            phase = "pinned Go build"
            exe = prepare_go(scratch)
            phase = "disposable MySQL"
            env = dict(OS_ENV, MYSQL_ROOT_PASSWORD=config["dbRoot"], MYSQL_PASSWORD=config["dbPassword"],
                       MYSQL_DATABASE=database, MYSQL_USER="identity_fixture", MYSQL_INITDB_SKIP_TZINFO="1")
            container = ""

            def remove_database():
                if container:
                    docker("rm", "-fv", container)
                elif docker("inspect", name, "--format", '{{index .Config.Labels "aics.identity.run"}}',
                            check=False) == nonce:
                    docker("rm", "-fv", name)

            stack.callback(remove_database)
            container = docker("run", "-d", "--pull", "never", "--name", name,
                               "--label", f"aics.identity.run={nonce}", "-p", f"{HOST}::3306",
                               *[arg for key in env if key.startswith("MYSQL_") for arg in ("-e", key)],
                               MYSQL_IMAGE, "--character-set-server=utf8mb4",
                               "--collation-server=utf8mb4_unicode_ci", "--default-time-zone=+08:00",
                               env=env, timeout=25)
            require(re.fullmatch(r"[a-f0-9]{64}", container))
            binding = docker("port", container, "3306/tcp")
            require(re.fullmatch(r"127\.0\.0\.1:[1-9]\d{3,4}", binding))
            db_port = binding.split(":")[1]

            def mysql(statement):
                return docker("exec", container, "sh", "-c",
                              'MYSQL_PWD="$MYSQL_PASSWORD" exec mysql --protocol=tcp -h127.0.0.1 -u"$MYSQL_USER" -N "$MYSQL_DATABASE" -e "$1"',
                              "sh", statement, check=False)

            wait_for(lambda: mysql("SELECT @@collation_database, @@session.time_zone, count(*) "
                                   "FROM information_schema.tables WHERE table_schema=DATABASE()")
                     == "utf8mb4_unicode_ci\t+08:00\t0", 40)
            phase = "pinned listener startup"
            fake = stack.enter_context(http.server.HTTPServer((HOST, 0), Embedding))
            fake.key, fake.calls = config["embeddingKey"], 0
            worker = threading.Thread(target=fake.serve_forever, daemon=True)
            worker.start()
            stack.callback(fake.shutdown)
            with socket.socket() as test:
                test.bind((HOST, 0))
                port = test.getsockname()[1]
            env = dict(OS_ENV, SERVER_HOST=HOST, SERVER_PORT=str(port), DB_HOST=HOST, DB_PORT=db_port,
                       DB_NAME=database, DB_USER="identity_fixture", DB_PASSWORD=config["dbPassword"],
                       ADMIN_USERNAME=config["admin"], ADMIN_PASSWORD=config["password"],
                       ENCRYPTION_KEY=config["key"], MILVUS_DISABLED="true", IP2REGION_DISABLED="true",
                       EMBEDDING_TYPE="openai", EMBEDDING_API_URL=f"http://{HOST}:{fake.server_port}",
                       EMBEDDING_API_KEY=fake.key, SYSTEM_LOG_MIN_LEVEL="none")
            process = subprocess.Popen([exe], cwd=exe.parent, env=env, stdin=subprocess.DEVNULL,
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            stack.callback(stop, process)
            wait_for(lambda: owns_listener(process, port), 25)
            require(mysql(
                "INSERT INTO embedding_configs "
                "(id, embedding_type, api_url, api_key, model, customer_can_use_kb, "
                "visitor_web_search_enabled, web_search_source, created_at, updated_at) "
                "VALUES (1, 'openai', '', '', 'text-embedding-3-small', 1, 0, 'custom', NOW(), NOW())"
            ) == "")
            print(f"http://{HOST}:{port}/", flush=True)
            phase = "live fixture attestation"
            command = commands.get(timeout=130)
            if command == "check":
                require(owns_listener(process, port) and fake.calls == 4)
                require(docker("inspect", container, "--format", "{{.Id}} {{.State.Running}}")
                        == f"{container} true")
                require(mysql("SELECT count(*) FROM users") == "1")
                print("verified", flush=True)
                require(commands.get(timeout=20) == "")
            else:
                require(command == "")
    except Exception:
        # Only controlled phase names leave the supervisor; subprocess output and exceptions never do.
        print(f"failed: {phase}", flush=True)
        return 1
    return 0


def main():
    commands = queue.Queue()

    def read():
        for line in sys.stdin:
            commands.put(line.rstrip("\n"))
        commands.put("")

    threading.Thread(target=read, daemon=True).start()
    try:
        return supervise(json.loads(commands.get(timeout=10)), commands)
    except Exception:
        return 1


if __name__ == "__main__":
    sys.exit(main())
