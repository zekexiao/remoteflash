"""Direct-IP first-contact fingerprint, pin persistence and reset loopback test.

Covers the native/FFI path with a real host:
  * fingerprint prompt matches the host's advertised identity
  * rejecting leaves no session and writes no pin
  * accepting activates and writes known_hosts
  * reconnecting with the pin does not prompt again
  * a reinstalled host (new identity, same address) fails with HostKeyChanged
  * deleting known_hosts (Settings -> clear fingerprints) restores TOFU
"""

import ctypes
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time

from relay_test_support import EXE, loopback, relay_ports, wait_for_line

HOST_KEY_REJECTED = 6
HOST_KEY_CHANGED = 1


def bind(lib, name, restype, *argtypes):
    fn = getattr(lib, "rf_" + name)
    fn.restype, fn.argtypes = restype, argtypes
    return fn


def wait_for(action, label, seconds=10):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := action():
            return value
        time.sleep(0.03)
    raise AssertionError(f"timed out waiting for {label}")


def formatted_fingerprint(hex_key):
    return " ".join(hex_key[i:i + 8] for i in range(0, len(hex_key), 8))


class Hosts:
    def __init__(self, exe):
        self.exe = str(exe)
        self.running = None

    def stop(self):
        if self.running is None:
            return
        process = self.running
        self.running = None
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()

    def start(self, state_dir, port, password):
        self.stop()
        state_dir = Path(state_dir)
        state_dir.mkdir(parents=True, exist_ok=True)
        log = state_dir.with_suffix(".host.log")
        with open(log, "w", encoding="utf-8") as out:
            self.running = subprocess.Popen(
                [self.exe, "--port", str(port), "--password", password, "--state-dir", str(state_dir),
                 "--no-harden-state"],
                stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT,
            )
        if not wait_for_line(str(log), "listening on UDP", time.monotonic() + 20):
            raise AssertionError("host did not start:\n" + log.read_text(errors="replace"))
        match = re.search(r"@event host-fingerprint ([0-9a-f]{64})", log.read_text(errors="replace"))
        assert match, log.read_text(errors="replace")
        return log, match.group(1)

    def close(self):
        self.stop()


class Harness:
    def __init__(self, library):
        ffi = ctypes.CDLL(library)
        self.ptr, self.int, self.str = ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p
        self.create = bind(ffi, "create", self.ptr)
        self.destroy = bind(ffi, "destroy", None, self.ptr)
        self.set_dir = bind(ffi, "set_state_dir", None, self.ptr, self.str)
        self.start = bind(ffi, "start_v2", self.int, self.ptr, self.str, self.int, self.str, self.str, self.str,
                          self.str, self.ptr, self.int, self.int, self.int, self.int, self.str, self.int,
                          self.int, self.ptr, self.int, self.str)
        self.state = bind(ffi, "state", self.int, self.ptr)
        self.prompt = bind(ffi, "host_key_prompt", self.ptr, self.ptr)
        self.respond = bind(ffi, "respond_host_key", None, self.ptr, self.int)
        self.free = bind(ffi, "free_string", None, self.ptr)

    def read_prompt(self, handle):
        address = self.prompt(handle)
        if not address:
            return None
        try:
            return ctypes.string_at(address).decode()
        finally:
            self.free(address)

    def create_handle(self, state_dir, port, password):
        handle = self.create()
        assert handle
        self.set_dir(handle, os.fsencode(state_dir))
        assert self.start(handle, b"127.0.0.1", port, password, None, None, None, None, 0, 0, 1, 0,
                          None, 0, 0, None, 1, None)
        return handle


def main(host, library):
    with tempfile.TemporaryDirectory(prefix="rf-direct-fingerprint-", ignore_cleanup_errors=True) as temp:
        root = Path(temp)
        port, _ = relay_ports(with_forwarder=False)
        password = b"test42"
        hosts = Hosts(host)
        ffi = Harness(library)
        try:
            _, host_key = hosts.start(root / "host-a", port, password.decode())
            expected_fp = formatted_fingerprint(host_key)
            client_state = root / "client"
            client_state.mkdir()
            pins = client_state / "known_hosts"

            # 1. Refuse the fingerprint: no session, no pin.
            handle = ffi.create_handle(client_state, port, password)
            try:
                prompt = wait_for(lambda: ffi.read_prompt(handle), "untrusted host fingerprint")
                target, fingerprint = prompt.splitlines()
                assert target == loopback(port) and fingerprint == expected_fp
                assert ffi.state(handle) == 0
                time.sleep(0.3)
                assert ffi.state(handle) == 0 and not pins.exists()
                ffi.respond(handle, 0)
                failure = wait_for(lambda: ffi.state(handle) >> 8, "fingerprint rejection")
                assert failure == HOST_KEY_REJECTED and not (ffi.state(handle) & 1)
                assert not pins.exists()
            finally:
                ffi.destroy(handle)

            # 2. Accept: activate and persist the pin.
            handle = ffi.create_handle(client_state, port, password)
            try:
                prompt = wait_for(lambda: ffi.read_prompt(handle), "fingerprint prompt")
                assert prompt.splitlines()[1] == expected_fp
                ffi.respond(handle, 1)
                wait_for(lambda: ffi.state(handle) & 1, "first activation")
            finally:
                ffi.destroy(handle)
            original = pins.read_text()
            assert original == f"ip:{loopback(port)} {host_key}\n", original

            # 3. Reconnect with the pin: no prompt, same pin.
            handle = ffi.create_handle(client_state, port, password)
            try:
                wait_for(lambda: ffi.state(handle) & 1, "pinned reconnect")
                assert ffi.read_prompt(handle) is None
                assert pins.read_text() == original
            finally:
                ffi.destroy(handle)

            # 4. Reinstalled host on the same address: refuse, no prompt, pin intact.
            _, new_host_key = hosts.start(root / "host-b", port, password.decode())
            assert new_host_key != host_key
            handle = ffi.create_handle(client_state, port, password)
            try:
                failure = wait_for(lambda: ffi.state(handle) >> 8, "changed host key refusal")
                assert failure == HOST_KEY_CHANGED and not (ffi.state(handle) & 1)
                assert ffi.read_prompt(handle) is None
                assert pins.read_text() == original
            finally:
                ffi.destroy(handle)

            # 5. Clear trusted fingerprints, then TOFU asks again for the new key.
            pins.unlink()
            handle = ffi.create_handle(client_state, port, password)
            try:
                prompt = wait_for(lambda: ffi.read_prompt(handle), "fingerprint after reset")
                assert prompt.splitlines()[1] == formatted_fingerprint(new_host_key)
                ffi.respond(handle, 1)
                wait_for(lambda: ffi.state(handle) & 1, "activation after reset")
            finally:
                ffi.destroy(handle)
            assert pins.read_text() == f"ip:{loopback(port)} {new_host_key}\n"
        finally:
            hosts.close()

    print("Direct fingerprint prompt, refusal, pin, changed-host rejection and reset verified")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
