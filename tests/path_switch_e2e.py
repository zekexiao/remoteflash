"""Standalone Forward loopback test for active-session path switching.

Covers:
  * relay UDP <-> punched direct UDP and relay UDP <-> TCP switches
  * SwitchAck loss: the 700 ms fallback still moves the session in time
  * authorization/clipboard stays usable after a handover
  * temporary-password rotation: the used password stops working and the
    rotated one connects; a new connection reports an auth failure instead of
    silently retrying forever
"""

import ctypes
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
from contextlib import ExitStack, contextmanager

from relay_test_support import EXE, loopback, relay_ports_n, start_process, wait_port, wait_for_line

ID = b"123456789"
KEY = b"path-switch-test-key"
HOST_PASSWORD = b"test42"
PATH_NAMES = {0: "relay-udp", 1: "direct-udp", 2: "tcp"}
AUTH_FAILED = 5
HOST_KEY_REJECTED = 6


def bind(lib, name, restype, *argtypes):
    fn = getattr(lib, "rf_" + name)
    fn.restype, fn.argtypes = restype, argtypes
    return fn


def wait_for(action, label, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := action():
            return value
        time.sleep(0.04)
    raise AssertionError(f"timed out waiting for {label}")


class ForwardDeployment:
    def __init__(self, bin_dir, root, label, password):
        self.bin_dir = Path(bin_dir)
        self.root = root / label
        self.root.mkdir(parents=True)
        self.password = password
        self.forwarder = None
        self.host = None
        self.forward_log = self.root / "forwarder.log"
        self.host_log = self.root / "host.log"
        self.key_file = root / "access-key"
        if not self.key_file.exists():
            self.key_file.write_bytes(KEY)
        self.forward_port, self.host_port = relay_ports_n(2)
        self.state = self.root / "host"
        self.state.mkdir()
        self.stack = ExitStack()

    def __enter__(self):
        self.stack.__enter__()
        self.forwarder = start_process(
            self.stack,
            [str(self.bin_dir / ("remoteflash_forwarder" + EXE)), "--standalone",
             "--port", str(self.forward_port), "--state-file", str(self.root / "bindings"),
             "--access-key-file", str(self.key_file), "--advertise-ip", "127.0.0.1"],
            log=str(self.forward_log), stdin=subprocess.DEVNULL,
        )
        wait_port(self.forward_port, self.forwarder)
        args = [str(self.bin_dir / ("remoteflash_host" + EXE)), "--server-mode", "forward",
                "--port", str(self.host_port), "--relay", loopback(self.forward_port),
                "--state-dir", str(self.state), "--id", ID.decode(), "--no-harden-state"]
        if self.password:
            args += ["--password", self.password.decode()]
        env = {**os.environ, "REMOTEFLASH_HOST_RELAY_KEY": KEY.decode()}
        self.host = start_process(self.stack, args, log=str(self.host_log), env=env, stdin=subprocess.DEVNULL)
        if not wait_for_line(str(self.host_log), "@event relay registered", time.monotonic() + 20):
            raise AssertionError("host did not register:\n" + self.host_log.read_text(errors="replace"))
        return self

    def __exit__(self, *exc):
        return self.stack.__exit__(*exc)

    def passwords(self):
        return re.findall(r"@event password (\S+)", self.host_log.read_text(errors="replace"))

    def initial_password(self):
        if self.password:
            return self.password
        values = self.passwords()
        assert values, self.host_log.read_text(errors="replace")
        return values[0].encode()


class Client:
    def __init__(self, library):
        ffi = ctypes.CDLL(library)
        self.ptr, self.int, self.str, self.u64 = ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint64
        self.create = bind(ffi, "create", self.ptr)
        self.destroy = bind(ffi, "destroy", None, self.ptr)
        self.set_dir = bind(ffi, "set_state_dir", None, self.ptr, self.str)
        self.start = bind(ffi, "start_v2", self.int, self.ptr, self.str, self.int, self.str, self.str, self.str,
                          self.str, self.ptr, self.int, self.int, self.int, self.int, self.str, self.int,
                          self.int, self.ptr, self.int, self.str)
        self.state = bind(ffi, "state", self.int, self.ptr)
        self.stats = bind(ffi, "fill_stats", self.int, self.ptr, ctypes.POINTER(ctypes.c_int64))
        self.effective = bind(ffi, "effective_allow", ctypes.c_uint32, self.ptr)
        self.prompt = bind(ffi, "host_key_prompt", self.ptr, self.ptr)
        self.respond = bind(ffi, "respond_host_key", None, self.ptr, self.int)
        self.post_clipboard = bind(ffi, "post_clipboard", self.int, self.ptr, self.int, self.ptr, self.int)
        self.free = bind(ffi, "free_string", None, self.ptr)

    def read_prompt(self, handle):
        address = self.prompt(handle)
        if not address:
            return None
        try:
            return ctypes.string_at(address).decode()
        finally:
            self.free(address)

    def read_path(self, handle):
        values = (ctypes.c_int64 * 22)()
        assert self.stats(handle, values)
        kind = values[18]
        return None if kind < 0 else int(kind)

    def connect(self, deployment, state_dir, password, *, force_relay=False, tcp_only=False, accept=True,
                timeout=12):
        handle = self.create()
        assert handle
        self.set_dir(handle, os.fsencode(state_dir))
        assert self.start(handle, b"", 0, password, loopback(deployment.forward_port).encode(), KEY, ID,
                          None, 0, 1 if force_relay else 0, 0, 1 if tcp_only else 0, None, 0, 0, None, 2, None)
        return handle


def connect_active(client, deployment, state_dir, password, **kwargs):
    handle = client.connect(deployment, state_dir, password, **kwargs)
    prompt = wait_for(lambda: client.read_prompt(handle), "host key prompt")
    if kwargs.get("accept", True):
        client.respond(handle, 1)
        wait_for(lambda: client.state(handle) & 1, "session activation")
    return handle, prompt


def wait_path(client, handle, label, seconds=12):
    def poll():
        path = client.read_path(handle)
        return None if path is None else (path,)
    return wait_for(poll, label, seconds)[0]


def record_path_changes(client, handle, seconds, expected_changes, start_kind):
    deadline = time.monotonic() + seconds
    last = start_kind
    changes = []
    while time.monotonic() < deadline and len(changes) < expected_changes:
        if not (client.state(handle) & 1):
            raise AssertionError("session dropped during path switch")
        path = client.read_path(handle)
        if path is not None and path != last:
            changes.append((time.monotonic(), path))
            last = path
        time.sleep(0.04)
    return changes


def test_udp_switches_with_ack_loss(client, bin_dir, root, library):
    os.environ["REMOTEFLASH_SWITCH_SEQUENCE"] = "2000:auto,1500:auto,1500:auto"
    os.environ["REMOTEFLASH_DROP_SWITCH_ACK"] = "1"
    try:
        with ForwardDeployment(bin_dir, root, "udp-switch", HOST_PASSWORD) as deployment:
            state_dir = root / "udp-client"
            state_dir.mkdir()
            handle, _ = connect_active(client, deployment, state_dir, HOST_PASSWORD)
            try:
                start_kind = wait_path(client, handle, "initial path")
                # Let the direct candidate prove too; force switches use auto.
                changes = record_path_changes(client, handle, 12, 3, start_kind)
                assert len(changes) == 3, (start_kind, changes, deployment.host_log.read_text(errors="replace")[-2000:])
                kinds = [start_kind] + [kind for _, kind in changes]
                assert 0 in kinds and 1 in kinds, kinds
                assert client.effective(handle) & (1 << 3) and client.effective(handle) & (1 << 4)
                assert "closed (path switch" in deployment.host_log.read_text(errors="replace")
                # Clipboard authorization and reliable delivery still work after handover.
                payload = b"path-switch-clipboard"
                wait_for(lambda: client.post_clipboard(handle, 1, payload, len(payload)) == 1,
                         "post clipboard after switch")
                wait_for(lambda: "clipboard: received" in deployment.host_log.read_text(errors="replace"),
                         "host clipboard after switch")
                assert client.state(handle) & 1
            finally:
                client.destroy(handle)
    finally:
        os.environ.pop("REMOTEFLASH_SWITCH_SEQUENCE", None)
        os.environ.pop("REMOTEFLASH_DROP_SWITCH_ACK", None)


def test_relay_tcp_roundtrip(client, bin_dir, root):
    os.environ["REMOTEFLASH_SWITCH_SEQUENCE"] = "7000:tcp,1500:relay"
    try:
        with ForwardDeployment(bin_dir, root, "tcp-switch", HOST_PASSWORD) as deployment:
            state_dir = root / "tcp-client"
            state_dir.mkdir()
            handle, _ = connect_active(client, deployment, state_dir, HOST_PASSWORD, force_relay=True)
            try:
                start_kind = wait_path(client, handle, "relay path")
                assert start_kind == 0, start_kind
                changes = record_path_changes(client, handle, 14, 2, start_kind)
                assert [kind for _, kind in changes] == [2, 0], changes
                assert client.state(handle) & 1
            finally:
                client.destroy(handle)
    finally:
        os.environ.pop("REMOTEFLASH_SWITCH_SEQUENCE", None)


def test_temporary_password_rotation(client, bin_dir, root):
    with ForwardDeployment(bin_dir, root, "rotation", b"") as deployment:
        original = deployment.initial_password()
        state_dir = root / "rotation-client"
        state_dir.mkdir()
        handle, _ = connect_active(client, deployment, state_dir, original)
        try:
            wait_for(lambda: len(deployment.passwords()) >= 2, "rotated temporary password")
            rotated = deployment.passwords()[-1].encode()
            assert rotated != original
        finally:
            client.destroy(handle)

        # The old temporary password only produces the auth failure that asks
        # the user for a new password; it does not activate.
        stale = client.connect(deployment, state_dir, original)
        try:
            failure = wait_for(lambda: client.state(stale) >> 8, "stale password failure", seconds=10)
            assert failure == AUTH_FAILED and not (client.state(stale) & 1), failure
        finally:
            client.destroy(stale)

        # The rotated password connects normally (fresh state dir so TOFU prompts).
        fresh_dir = root / "rotation-fresh"
        fresh_dir.mkdir()
        fresh, _ = connect_active(client, deployment, fresh_dir, rotated)
        try:
            assert client.state(fresh) & 1
        finally:
            client.destroy(fresh)


def main(bin_dir, library):
    client = Client(library)
    with tempfile.TemporaryDirectory(prefix="rf-path-switch-", ignore_cleanup_errors=True) as temp:
        root = Path(temp)
        test_udp_switches_with_ack_loss(client, bin_dir, root, library)
        test_relay_tcp_roundtrip(client, bin_dir, root)
        test_temporary_password_rotation(client, bin_dir, root)
    print("Active path switches (UDP relay/direct/TCP), SwitchAck retry and temp-password rotation verified")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
