"""Drive the Forward-specific native first-contact flow with a real host."""

import ctypes
from contextlib import ExitStack, contextmanager
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from relay_standalone_e2e import ID, KEY, server
from relay_test_support import loopback, relay_ports, start_process

HOST_PASSWORD = b"test42"
FORWARD_ACCESS_KEY_REJECTED = 7
DISCONNECTED_BY_HOST = 9
ffi = ctypes.CDLL(sys.argv[3])
ffi.rf_create.restype = ctypes.c_void_p
ffi.rf_start_v2.argtypes = [
    ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_char_p,
    ctypes.c_char_p, ctypes.c_char_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int,
    ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_int, ctypes.c_void_p,
    ctypes.c_int, ctypes.c_char_p,
]
ffi.rf_set_state_dir.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
ffi.rf_state.argtypes = [ctypes.c_void_p]
ffi.rf_host_key_prompt.argtypes = [ctypes.c_void_p]
ffi.rf_host_key_prompt.restype = ctypes.c_void_p
ffi.rf_session_details.argtypes = [ctypes.c_void_p]
ffi.rf_session_details.restype = ctypes.c_void_p
ffi.rf_respond_host_key.argtypes = [ctypes.c_void_p, ctypes.c_int]
ffi.rf_destroy.argtypes = [ctypes.c_void_p]
ffi.rf_free_string.argtypes = [ctypes.c_void_p]


@contextmanager
def session(port, client_dir, tcp_only, key=KEY):
    handle = ffi.rf_create()
    assert handle
    try:
        ffi.rf_set_state_dir(handle, os.fsencode(client_dir))
        assert ffi.rf_start_v2(handle, b"", 0, HOST_PASSWORD, loopback(port).encode(), key, ID,
                               None, 0, 1, 0, tcp_only, None, 0, 0, None, 2, None)
        yield handle
    finally:
        ffi.rf_destroy(handle)


def wait_for(get_value, label, seconds=6):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := get_value():
            return value
        time.sleep(0.03)
    raise AssertionError(f"timed out waiting for {label}")


def read_prompt(handle):
    address = ffi.rf_host_key_prompt(handle)
    if not address:
        return None
    try:
        return ctypes.string_at(address).decode()
    finally:
        ffi.rf_free_string(address)


def read_host_version(handle):
    address = ffi.rf_session_details(handle)
    if not address:
        return None
    try:
        for line in ctypes.string_at(address).decode().splitlines():
            key, _, value = line.partition("=")
            if key == "host_version":
                return value
    finally:
        ffi.rf_free_string(address)


@contextmanager
def deployment(root, key_file, label):
    port, host_port = relay_ports(with_forwarder=False)
    state = root / label
    state.mkdir()
    identity_init = [sys.argv[2], "--init-identity", "--state-dir", str(state)]
    headless = {key: value for key, value in os.environ.items() if key != "DISPLAY"}
    subprocess.run(identity_init, env=headless, check=True, timeout=5)
    identity = state / "identity.key"
    keypair = identity.read_bytes()
    assert len(keypair) == 96 and not (state / "device.id").exists()
    subprocess.run(identity_init, env=headless, check=True, timeout=5)
    assert identity.read_bytes() == keypair
    forward_log, host_log = state / "forwarder.log", state / "host.log"
    args = [sys.argv[1], "--standalone", "--port", str(port), "--state-file", str(state / "bindings"),
            "--access-key-file", str(key_file), "--advertise-ip", "127.0.0.1", "--relay-only"]
    with server(args, port, forward_log), ExitStack() as stack:
        env = {**os.environ, "REMOTEFLASH_HOST_RELAY_KEY": KEY.decode()}
        process = start_process(stack, [
            sys.argv[2], "--server-mode", "forward", "--port", str(host_port), "--relay", loopback(port),
            "--state-dir", str(state), "--id", ID.decode(), "--password", HOST_PASSWORD.decode(),
        ], log=host_log, env=env, stdin=subprocess.PIPE)
        def host_is_ready():
            assert process.poll() is None, host_log.read_text()
            return "@event relay registered" in host_log.read_text()
        try:
            wait_for(host_is_ready, "host registration")
            assert identity.read_bytes() == keypair
            yield port, process, host_log
        except BaseException:
            print(forward_log.read_text(), host_log.read_text(), file=sys.stderr)
            raise


def test_host_disconnect(port, process, host_log, client_dir):
    with session(port, client_dir, True) as handle:
        wait_for(lambda: ffi.rf_state(handle) & 1, "authenticated TCP session")

        def incoming_id():
            lines = host_log.read_text().splitlines()
            tcp_id = next((line.split("session ", 1)[1].split()[0] for line in reversed(lines)
                           if " activated over tcp," in line), None)
            snapshot = next((line for line in reversed(lines)
                             if line == "@event incoming" or line.startswith("@event incoming ")), "")
            return next((row.split(",")[0] for row in snapshot.split()[2:] if row.startswith(f"{tcp_id},")), None)

        session_id = wait_for(incoming_id, "host's incoming TCP session")
        process.stdin.write(f"disconnect {session_id}\n".encode())
        process.stdin.flush()
        state = wait_for(lambda: ffi.rf_state(handle) >> 8, "terminal TCP disconnect from host")
        assert state == DISCONNECTED_BY_HOST, state
        assert not (ffi.rf_state(handle) & 1)
    print("Host-initiated disconnect reached the controller over TCP relay")


def main():
    os.environ.pop("REMOTEFLASH_TCP_ONLY", None)
    with tempfile.TemporaryDirectory(prefix="rf-forward-trust-") as temp:
        root = Path(temp)
        key_file = root / "access-key"
        key_file.write_bytes(KEY)
        client_dir = root / "client"
        client_dir.mkdir()
        pins = client_dir / "known_hosts"
        with deployment(root, key_file, "first") as (first, process, host_log):
            for tcp_only in (False, True):
                with session(first, client_dir, tcp_only, key=b"wrong-test-key") as handle:
                    failure = wait_for(lambda: ffi.rf_state(handle) >> 8, "Forward access-key rejection")
                    assert failure == FORWARD_ACCESS_KEY_REJECTED
                    assert not ffi.rf_state(handle) & 1 and read_prompt(handle) is None and not pins.exists()
            with session(first, client_dir, False) as handle:
                prompt = wait_for(lambda: read_prompt(handle), "untrusted host fingerprint")
                assert prompt.splitlines()[0] == f"{loopback(first)} #{ID.decode()}"
                assert not pins.exists()
                time.sleep(0.3)
                assert ffi.rf_state(handle) == 0 and read_prompt(handle) == prompt and not pins.exists()
                ffi.rf_respond_host_key(handle, 1)
                wait_for(lambda: ffi.rf_state(handle) & 1, "authenticated session")
                version = wait_for(lambda: read_host_version(handle), "host version")
                assert version == sys.argv[4], f"host advertised {version}, expected {sys.argv[4]}"
                print(f"Host advertised its build version: {version}")
            original = pins.read_text()
            assert original.startswith(f"forward:{loopback(first)}#{ID.decode()} ")
            test_host_disconnect(first, process, host_log, client_dir)
            with deployment(root, key_file, "second") as (second, _, _), session(second, client_dir, True) as handle:
                wait_for(lambda: read_prompt(handle), "other deployment's fingerprint")
                ffi.rf_respond_host_key(handle, 0)
                wait_for(lambda: ffi.rf_state(handle) >> 8, "fingerprint rejection")
                assert not (ffi.rf_state(handle) & 1) and pins.read_text() == original
            pin_name = original.split()[0]
            pins.write_text(f"{pin_name} {'11' * 32}\n")
            with session(first, client_dir, True) as handle:
                wait_for(lambda: ffi.rf_state(handle) >> 8, "changed pinned key rejection")
                assert read_prompt(handle) is None and not (ffi.rf_state(handle) & 1)
    print("Forward rejects wrong access keys over UDP and TCP, requires TOFU, and scopes pins by deployment")


if __name__ == "__main__":
    main()
