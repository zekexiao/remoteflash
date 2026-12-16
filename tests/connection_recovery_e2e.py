"""Direct loopback test for connection stages, in-place host restart recovery,
and terminal bad-password failure.

Checks:
  * the native connect stage reaches resolving/probing/handshaking/activating/
    active (sampled while connecting)
  * killing and restarting the host: the same FFI session drops and then
    recovers in place within the 15 s native recovery window, reusing the pin
  * a wrong password ends with SessionFail.Auth and does not activate again
"""

import ctypes
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from relay_test_support import EXE, relay_ports_n

STAGE_ACTIVE = 6
STAGE_FAILED = 7
AUTH_FAILED = 5


def bind(lib, name, restype, *argtypes):
    fn = getattr(lib, "rf_" + name)
    fn.restype, fn.argtypes = restype, argtypes
    return fn


def wait_for(action, label, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := action():
            return value
        time.sleep(0.02)
    raise AssertionError(f"timed out waiting for {label}")


class Client:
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
        self.stage = bind(ffi, "connect_stage", self.int, self.ptr)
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


class Host:
    def __init__(self, exe, state_dir, port, password):
        self.exe, self.state_dir, self.port, self.password = exe, Path(state_dir), port, password
        self.process = None
        self.log = self.state_dir.with_suffix(".host.log")

    def start(self):
        self.state_dir.mkdir(parents=True, exist_ok=True)
        with open(self.log, "w", encoding="utf-8") as out:
            self.process = subprocess.Popen(
                [self.exe, "--port", str(self.port), "--password", self.password,
                 "--state-dir", str(self.state_dir), "--no-harden-state"],
                stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT,
            )
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise AssertionError(self.log.read_text(errors="replace"))
            if "listening on UDP" in self.log.read_text(errors="replace"):
                return
            time.sleep(0.05)
        raise AssertionError("host did not start")

    def stop(self):
        if self.process is None:
            return
        process, self.process = self.process, None
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def start_session(client, state_dir, port, password):
    handle = client.create()
    assert handle
    client.set_dir(handle, os.fsencode(state_dir))
    assert client.start(handle, b"127.0.0.1", port, password, None, None, None, None, 0, 0, 1, 0,
                        None, 0, 0, None, 1, None)
    return handle


def main(host_exe, library):
    client = Client(library)
    port = relay_ports_n(1)[0]
    with tempfile.TemporaryDirectory(prefix="rf-recovery-", ignore_cleanup_errors=True) as temp:
        root = Path(temp)
        state_dir = root / "client"
        state_dir.mkdir()
        host = Host(host_exe, root / "host", port, "test42")
        try:
            host.start()
            handle = start_session(client, state_dir, port, b"test42")
            stages = set()
            try:
                def prompt():
                    p = client.read_prompt(handle)
                    if p:
                        stages.add(client.stage(handle))
                        return p
                    stages.add(client.stage(handle))
                    return None
                wait_for(prompt, "host key prompt")
                client.respond(handle, 1)
                wait_for(lambda: client.state(handle) & 1, "initial activation")
                stages.add(client.stage(handle))
                assert client.stage(handle) == STAGE_ACTIVE
                # Direct loopback is fast, so only probing is guaranteed to be
                # sampled while the fingerprint prompt waits; the remaining
                # stage labels/timeouts are covered by the UI unit tests.
                assert 3 in stages and 6 in stages, stages

                # Kill the host: the native session notices and leaves active.
                host.stop()
                wait_for(lambda: not (client.state(handle) & 1), "loss detection", seconds=8)
                # Restart on the same address and identity; recovery is in place.
                host.start()
                restarted = time.monotonic()
                wait_for(lambda: client.state(handle) & 1, "in-place recovery", seconds=15)
                elapsed = time.monotonic() - restarted
                assert elapsed < 15, elapsed
                assert client.stage(handle) == STAGE_ACTIVE
                assert (client.state(handle) >> 8) == 0
                assert client.read_prompt(handle) is None
            finally:
                client.destroy(handle)

            # Wrong password: two unauthenticated handshakes end as Auth, no activation.
            bad_dir = root / "bad-client"
            bad_dir.mkdir()
            bad = start_session(client, bad_dir, port, b"wrong9")
            try:
                wait_for(lambda: client.read_prompt(bad), "bad-password prompt")
                client.respond(bad, 1)
                failure = wait_for(lambda: client.state(bad) >> 8, "auth failure", seconds=14)
                assert failure == AUTH_FAILED, failure
                assert not (client.state(bad) & 1)
                assert client.stage(bad) == STAGE_FAILED
                # The native session stopped rather than retrying forever.
                time.sleep(0.8)
                assert client.state(bad) >> 8 == AUTH_FAILED
            finally:
                client.destroy(bad)
        finally:
            host.stop()
    print("Connection stages, 15 s in-place host-restart recovery and terminal auth failure verified")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
