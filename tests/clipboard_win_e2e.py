"""Windows clipboard + session authorization loopback test through the FFI.

Verifies:
  * initial SessionOpen authorization is used as-is (no redundant AllowUpdate)
  * host -> client text and clear versions arrive after host clipboard changes
  * client -> host text version is applied to the Windows clipboard
  * disabling clipboard sync revokes both directions and stops sends
  * re-enabling publishes a new revision and restores both directions
"""

import ctypes
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from relay_test_support import loopback, relay_ports, wait_for_line

CLIP_TEXT_BITS = (1 << 3) | (1 << 4) | (1 << 5)  # to-host, from-host, paste
CF_UNICODETEXT = 13
GMEM_MOVEABLE = 0x0002


def bind(lib, name, restype, *argtypes):
    fn = getattr(lib, "rf_" + name)
    fn.restype, fn.argtypes = restype, argtypes
    return fn


def wait_for(action, label, seconds=8):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if result := action():
            return result
        time.sleep(0.03)
    raise AssertionError(f"timed out waiting for {label}")


class WinClipboard:
    def __init__(self):
        self.user32 = ctypes.windll.user32
        self.kernel32 = ctypes.windll.kernel32
        self.kernel32.GlobalAlloc.restype = ctypes.c_void_p
        self.kernel32.GlobalAlloc.argtypes = [ctypes.c_uint, ctypes.c_size_t]
        self.kernel32.GlobalLock.restype = ctypes.c_void_p
        self.kernel32.GlobalLock.argtypes = [ctypes.c_void_p]
        self.kernel32.GlobalUnlock.argtypes = [ctypes.c_void_p]
        self.user32.GetClipboardData.restype = ctypes.c_void_p
        self.user32.GetClipboardData.argtypes = [ctypes.c_uint]
        self.user32.SetClipboardData.restype = ctypes.c_void_p
        self.user32.SetClipboardData.argtypes = [ctypes.c_uint, ctypes.c_void_p]

    def open(self):
        for _ in range(20):
            if self.user32.OpenClipboard(None):
                return True
            time.sleep(0.02)
        return False

    def get_text(self):
        if not self.open():
            return None
        try:
            handle = self.user32.GetClipboardData(CF_UNICODETEXT)
            if not handle:
                return ""
            pointer = self.kernel32.GlobalLock(handle)
            if not pointer:
                return ""
            try:
                return ctypes.wstring_at(pointer)
            finally:
                self.kernel32.GlobalUnlock(handle)
        finally:
            self.user32.CloseClipboard()

    def set_text(self, text):
        assert self.open(), "cannot open Windows clipboard"
        try:
            assert self.user32.EmptyClipboard()
            data = (text + "\0").encode("utf-16-le")
            handle = self.kernel32.GlobalAlloc(GMEM_MOVEABLE, len(data))
            assert handle
            pointer = self.kernel32.GlobalLock(handle)
            assert pointer
            ctypes.memmove(pointer, data, len(data))
            self.kernel32.GlobalUnlock(handle)
            assert self.user32.SetClipboardData(CF_UNICODETEXT, handle)
        finally:
            self.user32.CloseClipboard()

    def clear(self):
        assert self.open(), "cannot open Windows clipboard"
        try:
            assert self.user32.EmptyClipboard()
        finally:
            self.user32.CloseClipboard()


def main(host_exe, library):
    ffi = ctypes.CDLL(library)
    ptr, integer, string, clock = ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint64
    create = bind(ffi, "create", ptr)
    destroy = bind(ffi, "destroy", None, ptr)
    set_dir = bind(ffi, "set_state_dir", None, ptr, string)
    start = bind(ffi, "start_v2", integer, ptr, string, integer, string, string, string, string,
                 ptr, integer, integer, integer, integer, string, integer, integer, ptr, integer, string)
    prompt = bind(ffi, "host_key_prompt", ptr, ptr)
    respond = bind(ffi, "respond_host_key", None, ptr, integer)
    state = bind(ffi, "state", integer, ptr)
    effective = bind(ffi, "effective_allow", ctypes.c_uint32, ptr)
    enabled = bind(ffi, "set_clipboard_sync_enabled", None, ptr, integer)
    post = bind(ffi, "post_clipboard", integer, ptr, integer, ptr, integer)
    fetch = bind(ffi, "fetch_clipboard", ptr, ptr, ctypes.POINTER(integer), ctypes.POINTER(integer),
                 ctypes.POINTER(clock))
    report = bind(ffi, "report_clipboard_result", None, ptr, clock, integer)
    free = bind(ffi, "free_string", None, ptr)

    def receive(handle):
        mode, length, version = integer(), integer(), clock()
        data = fetch(handle, ctypes.byref(mode), ctypes.byref(length), ctypes.byref(version))
        if not data:
            return None
        try:
            return mode.value, ctypes.string_at(data, length.value), version.value
        finally:
            free(data)

    def receive_and_apply(handle, expected_mode, expected_data, label):
        def poll():
            item = receive(handle)
            if not item:
                return None
            assert item[:2] == (expected_mode, expected_data), item
            report(handle, item[2], 1)
            return item
        return wait_for(poll, label)

    with tempfile.TemporaryDirectory(prefix="rf-clip-win-", ignore_cleanup_errors=True) as temp:
        root = Path(temp)
        port, _ = relay_ports(with_forwarder=False)
        host_dir, client_dir = root / "host", root / "client"
        host_dir.mkdir()
        client_dir.mkdir()
        log = root / "host.log"
        with open(log, "w", encoding="utf-8") as out:
            child = subprocess.Popen(
                [host_exe, "--port", str(port), "--password", "test42", "--state-dir", str(host_dir),
                 "--no-harden-state"],
                stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT,
            )
        handle = create()
        clipboard = WinClipboard()
        try:
            assert wait_for_line(str(log), "listening on UDP", time.monotonic() + 20), log.read_text(errors="replace")
            set_dir(handle, os.fsencode(client_dir))
            assert start(handle, b"127.0.0.1", port, b"test42", None, None, None, None, 0, 0, 1, 0,
                         None, 0, 0, None, 1, None)

            def read_prompt():
                address = prompt(handle)
                if not address:
                    return None
                try:
                    return ctypes.string_at(address).decode()
                finally:
                    free(address)

            wait_for(read_prompt, "host key prompt")
            respond(handle, 1)
            wait_for(lambda: state(handle) & 1, "activation")
            assert effective(handle) & CLIP_TEXT_BITS == CLIP_TEXT_BITS
            time.sleep(0.4)
            host_lines = log.read_text(errors="replace").splitlines()
            # SessionOpen carried revision 1; the file-browser bits join once
            # the host advertises them (revision 2), and no further update is
            # sent before the user changes a setting.
            revisions = [line for line in host_lines if "client authorization rev " in line]
            assert len(revisions) == 1 and "client authorization rev 2 allow 0x37f" in revisions[0], revisions

            # Host -> client text and clear receipts.
            clipboard.set_text("host-to-client-1")
            item = receive_and_apply(handle, 1, b"host-to-client-1", "host text version")
            assert item[2] > 0
            clipboard.clear()
            receive_and_apply(handle, 2, b"", "host clear version")

            # Client -> host text.
            wait_for(lambda: post(handle, 1, b"client-to-host-1", len(b"client-to-host-1")) == 1,
                     "client clipboard permission")
            wait_for(lambda: clipboard.get_text() == "client-to-host-1", "host clipboard text")

            # Revoke local clipboard permissions: AllowUpdate revision 3.
            enabled(handle, 0)
            wait_for(lambda: (effective(handle) & CLIP_TEXT_BITS) == 0, "clipboard revocation")
            wait_for(lambda: "client authorization rev 3" in log.read_text(errors="replace"),
                     "host AllowUpdate revision 3")
            assert post(handle, 1, b"blocked", 7) == 0
            clipboard.set_text("during-revoke")
            deadline = time.monotonic() + 0.8
            while time.monotonic() < deadline:
                assert receive(handle) is None
                time.sleep(0.04)

            # Re-enable: revision 4 and clipboard works again in both directions.
            enabled(handle, 1)
            wait_for(lambda: effective(handle) & CLIP_TEXT_BITS == CLIP_TEXT_BITS, "clipboard re-enable")
            wait_for(lambda: "client authorization rev 4" in log.read_text(errors="replace"),
                     "host AllowUpdate revision 4")
            clipboard.set_text("after-reenable")
            receive_and_apply(handle, 1, b"after-reenable", "host text after re-enable")
            wait_for(lambda: post(handle, 1, b"client-after-reenable",
                                  len(b"client-after-reenable")) == 1, "client clipboard after re-enable")
            wait_for(lambda: clipboard.get_text() == "client-after-reenable", "host text after re-enable")
        finally:
            destroy(handle)
            child.terminate()
            try:
                child.wait(timeout=5)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait()

    print("Clipboard text/clear receipts, revoke/re-enable and initial authorization verified")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
