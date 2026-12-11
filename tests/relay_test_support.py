"""Shared fixtures and I/O for the end-to-end tests."""

import base64
import json
import os
import re
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from contextlib import ExitStack, contextmanager
from urllib.parse import urlencode

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_BIN = os.path.join(ROOT, "build", "win-release", "bin")
EXE = ".exe" if os.name == "nt" else ""
DEFAULT_MASTER_PORT = 47810
DEFAULT_FORWARDER_PORT = 47811
# CTest reports this exit code as "skipped".
SKIP_RETURN_CODE = 77
RECORD_SIZE = struct.Struct("<H")
STEADY_RE = re.compile(
    r"steady path=(?P<path>[\w-]+) frames=(?P<frames>\d+) lossEvents=(?P<loss_events>\d+) "
    r"lostPackets=(?P<lost_packets>\d+) nacks=(?P<nacks>\d+) backlogDrops=(?P<backlog_drops>\d+) "
    r"rttMs=(?P<rtt>[-\d.]+) quality=(?P<quality>\d+)"
)


def frame(record: bytes) -> bytes:
    return RECORD_SIZE.pack(len(record)) + record


def read_exact(sock: socket.socket, size: int) -> bytes:
    data = bytearray()
    while len(data) < size:
        chunk = sock.recv(size - len(data))
        if not chunk:
            raise EOFError(f"expected {size} bytes, got {len(data)}")
        data.extend(chunk)
    return bytes(data)


def read_record(sock: socket.socket) -> bytes:
    (size,) = RECORD_SIZE.unpack(read_exact(sock, RECORD_SIZE.size))
    return read_exact(sock, size)


def wait_port(port: int, process: subprocess.Popen, timeout: float = 10.0) -> None:
    deadline = time.monotonic() + timeout
    while (remaining := deadline - time.monotonic()) > 0:
        if (status := process.poll()) is not None:
            raise SystemExit(f"process exited with status {status} before port {port} opened")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=min(remaining, 0.5)):
                return
        except OSError:
            time.sleep(min(remaining, 0.05))
    raise SystemExit(f"port {port} did not open")


def stop_process(process: subprocess.Popen, timeout=5, terminate=True) -> None:
    if terminate:
        process.terminate()
    try:
        process.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


def start_process(stack, args, *, log=None, env=None, stderr=subprocess.DEVNULL,
                  stop_timeout=5, terminate=True, stdin=None):
    if log is None:
        process = subprocess.Popen(args, stdin=stdin, stdout=subprocess.DEVNULL, stderr=stderr, env=env)
    else:
        with open(log, "w", encoding="utf-8") as out:
            process = subprocess.Popen(args, stdin=stdin, stdout=out, stderr=subprocess.STDOUT, env=env)
    stack.callback(stop_process, process, stop_timeout, terminate)
    return process


@contextmanager
def relay_fixture(name):
    with ExitStack() as stack:
        temp = tempfile.mkdtemp(prefix=f"rf-{name}-")
        stack.callback(shutil.rmtree, temp, ignore_errors=True)
        yield sys.argv[1] if len(sys.argv) > 1 else DEFAULT_BIN, temp, stack


def relay_ports(with_forwarder=True):
    with ExitStack() as stack:
        master = _reserve_port(stack, (0, 2))  # The master uses UDP port + 2 for NAT probes.
        admin = _reserve_port(stack)
        return (master, _reserve_port(stack, (0,)), admin) if with_forwarder else (master, admin)


def relay_ports_n(count):
    """Reserves `count` distinct free ports in one batch.

    A test that needs the relay, the public API, the private console and
    forwarders takes them from a single call, so it cannot pick the same port
    twice. The first port keeps the master's UDP + 2 NAT probe port free.
    """
    with ExitStack() as stack:
        return tuple(_reserve_port(stack, (0, 2) if index == 0 else (0,)) for index in range(count))


def _reserve_port(stack, udp_offsets=()):
    for _ in range(20):
        with ExitStack() as attempt:
            tcp = attempt.enter_context(socket.socket())
            tcp.bind(("127.0.0.1", 0))
            port = tcp.getsockname()[1]
            if port + max(udp_offsets, default=0) > 65535:
                continue
            try:
                for offset in udp_offsets:
                    udp = attempt.enter_context(socket.socket(type=socket.SOCK_DGRAM))
                    udp.bind(("127.0.0.1", port + offset))
            except OSError:
                continue
            stack.enter_context(attempt.pop_all())
            return port
    raise RuntimeError("could not find free relay test ports")


def require_postgres(name="REMOTEFLASH_TEST_POSTGRES"):
    """The master keeps its accounts in PostgreSQL, so a test that needs one
    skips when the environment does not configure a database."""
    value = os.environ.get(name)
    if not value:
        print(f"{name} is not configured")
        return None
    return value


def start_master(stack, bin_dir, temp, *options, port=None, admin_port=None, public_port=None,
                 postgres=None, deployment_id="rf-test-deployment", forwarder_secret="test-forwarder-secret",
                 admin_key="test-admin-key", account_dir=None, public_origin=None, **process_options):
    """Starts the enterprise master.

    The master is enterprise-only: it needs a deployment id, an account
    directory with the signing key, a PostgreSQL connection string in the
    environment and two HTTP listeners - the customer API on --public-addr and
    the private console on --admin-addr - with different ports.
    """
    exe = os.path.join(bin_dir, "master", "remoteflash_master" + EXE)
    if not os.path.exists(exe):
        exe = os.path.join(bin_dir, "remoteflash_master" + EXE)
    if port is None:
        port = DEFAULT_MASTER_PORT
    if admin_port is None or public_port is None:
        raise ValueError("the master needs a public and an admin port")
    args = [exe, "--deployment-id", deployment_id, "--port", str(port),
            "--public-addr", loopback(public_port), "--admin-addr", loopback(admin_port),
            "--account-dir", account_dir or os.path.join(temp, "account"),
            "--forwarder-secret", forwarder_secret, "--admin-key", admin_key]
    if public_origin is None:
        public_origin = "http://" + loopback(public_port)
    if public_origin:
        args += ["--public-origin", public_origin]
    env = dict(process_options.pop("env", None) or os.environ)
    if postgres:
        env["REMOTEFLASH_POSTGRES"] = postgres
    log = process_options.pop("log", None) or os.path.join(temp, "master.log")
    master = start_process(stack, args + list(options), log=log, env=env, **process_options)
    wait_port(port, master)
    wait_port(public_port, master)
    wait_port(admin_port, master)
    return master


def start_forwarder(stack, bin_dir, *, port=None, master_port=None, secret=None, extra=(), **process_options):
    args = [os.path.join(bin_dir, "remoteflash_forwarder" + EXE), "--advertise-ip", "127.0.0.1",
            "--master", "127.0.0.1" if master_port is None else loopback(master_port)]
    if port is not None:
        args += ["--port", str(port)]
    if secret is not None:
        args += ["--master-secret", secret]
    return start_process(stack, args + list(extra), **process_options)


def loopback(port):
    return f"127.0.0.1:{port}"


def connect(port):
    return socket.create_connection(("127.0.0.1", port), timeout=5)


def http_json(url, method="GET", body=None, headers=None, *, accept_error=False):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(url, data=data, method=method, headers=headers or {})
    if data is not None or accept_error:
        request.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        if not accept_error:
            raise
        with error:
            raw = error.read()
        try:
            return error.code, json.loads(raw or b"{}")
        except json.JSONDecodeError:
            return error.code, {}


def account_auth(payload: bytes) -> bytes:
    """The account-mode credential trailer: mode, timestamp and the payload the
    account control plane signed."""
    return bytes([2]) + struct.pack("<Q", int(time.time())) + struct.pack("<H", len(payload)) + payload


class EnterpriseAccount:
    """The enterprise account API of one organization.

    Every master deployment is an organization now, so a test that wants to
    use the relay data plane enrolls a computer first: an administrator creates
    a user, the user signs in, a registration link enrolls the computer and
    the control plane issues the device certificate and the session grants.
    """

    def __init__(self, customer, private, admin_key, email, password="rf-test-password"):
        self.customer = customer
        self.private = private
        self.admin_key = admin_key
        self.email = email
        self.password = password
        self.token = ""
        self.org = ""
        self.user_id = ""

    def create_user(self, role="admin"):
        body = {"email": self.email, "password": self.password, "role": role}
        status, created = http_json(self.private + "/v1/admin/users", "POST", body,
                                    {"X-Admin-Key": self.admin_key}, accept_error=True)
        if status == 400 and created.get("error") == "org_required":
            # The database already holds more than one organization, so the
            # console has to name the one the member joins.
            organizations = http_json(self.private + "/api/orgs",
                                      headers={"X-Admin-Key": self.admin_key})[1]
            body["org"] = organizations[0]["id"]
            status, created = http_json(self.private + "/v1/admin/users", "POST", body,
                                        {"X-Admin-Key": self.admin_key}, accept_error=True)
        assert status == 201, (status, created)
        self.org = created["org"]
        self.user_id = created["user"]["id"]
        return created

    def sign_in(self):
        status, start = http_json(self.customer + "/v1/signin/start", "POST", {}, accept_error=True)
        assert status == 200, start
        state = start["url"].split("state=", 1)[1]
        fields = {"state": state, "email": self.email, "password": self.password,
                  "confirmation": start["confirmation"]}
        request = urllib.request.Request(self.customer + "/v1/signin", data=urlencode(fields).encode(),
                                         headers={"Content-Type": "application/x-www-form-urlencoded"})
        with urllib.request.urlopen(request, timeout=10) as response:
            assert response.status == 200
        status, session = http_json(self.customer + "/v1/signin/poll", "POST", {"poll": start["poll"]},
                                    accept_error=True)
        assert status == 200, session
        self.token = session["token"]
        return self.token

    def join_link(self, name="rf-test"):
        status, link = http_json(self.private + f"/admin/v1/orgs/{self.org}/join-links", "POST",
                                 {"name": name, "max_uses": 1, "expires_in": 3600},
                                 {"Authorization": "Bearer " + self.token}, accept_error=True)
        assert status == 201, (status, link)
        return link["token"]

    def claim(self, token, host_key, name="rf-test-host", allow_control=False):
        status, claim = http_json(self.customer + "/v1/join/claim", "POST",
                                  {"token": token, "host_key": base64.b64encode(host_key).decode(),
                                   "name": name, "allow_control": allow_control}, accept_error=True)
        assert status == 201, (status, claim)
        return claim

    def enroll(self, host_key, name="rf-test-host", allow_control=False):
        """Registers a computer and returns its device id and certificate."""
        claim = self.claim(self.join_link(), host_key, name, allow_control)
        return claim["device_id"], base64.b64decode(claim["cert"]), claim

    def grant(self, device_id, controller_key, session_id=""):
        status, body = http_json(self.customer + f"/v2/devices/{device_id}/session-grants", "POST",
                                 {"controller_key": base64.b64encode(controller_key).decode(),
                                  "session_id": session_id},
                                 {"Authorization": "Bearer " + self.token}, accept_error=True)
        assert status == 201, (status, body)
        return base64.b64decode(body["grant"])


def wait_for_line(path, needle, deadline):
    while time.monotonic() < deadline:
        try:
            with open(path, encoding="utf-8", errors="replace") as log:
                if any(needle in line for line in log):
                    return True
        except OSError:
            pass
        time.sleep(0.1)
    return False


def read_lines(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as log:
            return log.read().splitlines()
    except OSError:
        return []


def capture_paths(name, keep_state=False):
    work = os.path.join(tempfile.gettempdir(), name)
    if not keep_state:
        shutil.rmtree(work, ignore_errors=True)
    host_data, probe_data = (os.path.join(work, name) for name in ("host", "probe"))
    for path in (host_data, probe_data):
        os.makedirs(path, exist_ok=True)
    return work, host_data, probe_data


def start_capture_host(stack, args, exe, data, log):
    command = [exe, "--port", str(args.host_port), "--password", args.password,
               "--fps", str(args.fps), "--bitrate", str(args.bitrate), "--codec", args.codec]
    start_process(stack, command, log=log, env={**os.environ, "APPDATA": data})
    if not wait_for_line(log, "listening on UDP", time.monotonic() + 20):
        raise SystemExit("host did not start:\n" + "\n".join(read_lines(log)))


def run_probe(exe, port, password, watch_ms, data, timeout_grace):
    env = {**os.environ, "APPDATA": data, "PROBE_WATCH_MS": str(watch_ms), "PROBE_NO_CHANGE": "1"}
    probe = subprocess.run([exe, "127.0.0.1", str(port), password], capture_output=True, text=True,
                           timeout=watch_ms / 1000.0 + timeout_grace, env=env)
    return (probe.stdout or "") + (probe.stderr or "")
