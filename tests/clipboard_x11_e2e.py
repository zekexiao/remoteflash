"""Round trip text and a multi-chunk PNG between X11 and the client ABI."""

from contextlib import ExitStack
import ctypes as c
from ctypes.util import find_library
import os
from pathlib import Path
import random
import struct
import subprocess
import sys
import tempfile
import time
import zlib

from relay_test_support import relay_ports, start_process


def bind(lib, name, restype, *argtypes):
    fn = getattr(lib, "rf_" + name)
    fn.restype, fn.argtypes = restype, argtypes
    return fn


def wait_for(action, message, timeout=8):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := action():
            return result
        time.sleep(0.04)
    raise AssertionError(f"timed out waiting for {message}")


def image(seed):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

    rng = random.Random(seed)
    width, height = 384, 280
    raw = b"".join(b"\0" + rng.randbytes(width * 3) for _ in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def abandon_incremental_request():
    x11 = c.CDLL(find_library("X11"))
    ptr, atom, integer = c.c_void_p, c.c_ulong, c.c_int

    def x(name, restype, *argtypes):
        fn = getattr(x11, "X" + name)
        fn.restype, fn.argtypes = restype, (ptr, *argtypes)
        return fn

    display = x("OpenDisplay", ptr)(None)
    assert display
    try:
        root = x("DefaultRootWindow", atom)(display)
        window = x("CreateSimpleWindow", atom, atom, integer, integer, c.c_uint, c.c_uint,
                   c.c_uint, atom, atom)(display, root, 0, 0, 1, 1, 0, 0, 0)
        intern = x("InternAtom", atom, c.c_char_p, integer)
        selection, target, prop, incr = (intern(display, name, 0) for name in
                                        (b"CLIPBOARD", b"image/png", b"RF_TEST_INCR", b"INCR"))
        x("ConvertSelection", integer, atom, atom, atom, atom, atom)(display, selection, target, prop, window, 0)
        get = x("GetWindowProperty", integer, atom, atom, c.c_long, c.c_long, integer, atom,
                c.POINTER(atom), c.POINTER(integer), c.POINTER(atom), c.POINTER(atom), c.POINTER(ptr))
        free = x11.XFree
        free.argtypes = [ptr]

        def incremental():
            type_, format_, count, remaining, data = atom(), integer(), atom(), atom(), ptr()
            assert get(display, window, prop, 0, 1, 0, 0, c.byref(type_), c.byref(format_),
                       c.byref(count), c.byref(remaining), c.byref(data)) == 0
            if data:
                free(data)
            return type_.value == incr

        wait_for(incremental, "X11 INCR offer")
        # Delete acknowledges the offer. Hold the server while destroying the
        # window so the clipboard owner cannot send its next chunk in between.
        x("GrabServer", integer)(display)
        x("DeleteProperty", integer, atom, atom)(display, window, prop)
        x("DestroyWindow", integer, atom)(display, window)
        x("UngrabServer", integer)(display)
        x("Sync", integer, integer)(display, 0)
    finally:
        x("CloseDisplay", integer)(display)


def main(host, library, xclip):
    ffi = c.CDLL(library)
    ptr, integer, string, clock = c.c_void_p, c.c_int, c.c_char_p, c.c_uint64
    create = bind(ffi, "create", ptr)
    destroy = bind(ffi, "destroy", None, ptr)
    start = bind(ffi, "start_v2", integer, ptr, string, integer, string, string, string, string,
                 ptr, integer, integer, integer, integer, string, integer, integer, ptr, integer, string)
    set_dir = bind(ffi, "set_state_dir", None, ptr, string)
    prompt = bind(ffi, "host_key_prompt", ptr, ptr)
    respond = bind(ffi, "respond_host_key", None, ptr, integer)
    state = bind(ffi, "state", integer, ptr)
    post = bind(ffi, "post_clipboard", integer, ptr, integer, ptr, integer)
    fetch = bind(ffi, "fetch_clipboard", ptr, ptr, c.POINTER(integer), c.POINTER(integer), c.POINTER(clock))
    report = bind(ffi, "report_clipboard_result", None, ptr, clock, integer)
    free = bind(ffi, "free_string", None, ptr)
    enabled = bind(ffi, "set_clipboard_sync_enabled", None, ptr, integer)
    config = bind(ffi, "set_config", None, ptr, integer, integer, integer, integer)

    def receive(handle):
        mode, length, version = integer(), integer(), clock()
        p = fetch(handle, c.byref(mode), c.byref(length), c.byref(version))
        if not p:
            return None
        try:
            return mode.value, c.string_at(p, length.value), version.value
        finally:
            free(p)

    with tempfile.TemporaryDirectory(prefix="rf-clipboard-") as temp, ExitStack() as stack:
        root = Path(temp)
        host_dir, client_dir = root / "host", root / "client"
        host_dir.mkdir()
        client_dir.mkdir()
        port, _ = relay_ports(with_forwarder=False)
        log = root / "host.log"
        child = start_process(stack, [host, "--server-mode", "direct-ip", "--port", str(port),
                                     "--state-dir", str(host_dir), "--password", "test42"],
                              log=log, stdin=subprocess.DEVNULL)
        handle = create()
        assert handle
        stack.callback(destroy, handle)
        set_dir(handle, os.fsencode(client_dir))
        assert start(handle, b"127.0.0.1", port, b"test42", None, None, None, None, 0, 0, 1, 0, None, 0, 0, None, 1, None)

        def read_prompt():
            assert child.poll() is None
            p = prompt(handle)
            if p:
                free(p)
                return True
            return False

        def set_selection(target, data):
            args = [xclip, "-selection", "clipboard", "-target", target, "-in"]
            subprocess.run(args, input=data, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                           check=True, timeout=3)

        def selection_is(target, data):
            args = [xclip, "-selection", "clipboard", "-target", target, "-out"]
            result = subprocess.run(args, capture_output=True, timeout=3)
            return result.returncode == 0 and result.stdout == data

        def verify_host_to_client(target, mode, data):
            set_selection(target, data)

            def expected():
                item = receive(handle)
                if item:
                    success = item[:2] == (mode, data)
                    report(handle, item[2], success)
                    return success
                return False

            wait_for(expected, target + " from host")

        def verify_client_to_host(target, mode, data):
            wait_for(lambda: post(handle, mode, data, len(data)) == 1, "clipboard permission")
            wait_for(lambda: selection_is(target, data), target + " from client")

        try:
            wait_for(read_prompt, "host fingerprint")
            respond(handle, 1)
            wait_for(lambda: state(handle) & 1, "session activation")
            verify_host_to_client("UTF8_STRING", 1, "from host ✓".encode())
            verify_client_to_host("UTF8_STRING", 1, "from client ✓".encode())
            verify_host_to_client("image/png", 3, image(123))
            verify_client_to_host("image/png", 3, image(321))
            abandon_incremental_request()
            verify_client_to_host("image/png", 3, image(322))

            enabled(handle, 0)
            config(handle, 8, 30, -1, -1)
            assert post(handle, 1, b"blocked", 7) == 0
            png = image(456)
            assert post(handle, 3, png, len(png)) == 0
            set_selection("UTF8_STRING", b"not shared")
            deadline = time.monotonic() + 0.8
            while time.monotonic() < deadline:
                assert receive(handle) is None
                time.sleep(0.04)
            assert selection_is("UTF8_STRING", b"not shared")

            enabled(handle, 1)
            verify_client_to_host("UTF8_STRING", 1, b"client text after re-enabling")
            verify_host_to_client("UTF8_STRING", 1, b"host text after re-enabling")
        except BaseException:
            print(log.read_text(), file=sys.stderr)
            raise

    print("X11 clipboard text and multi-chunk PNG passed in both directions; toggle off/on passed.")


if __name__ == "__main__":
    main(*sys.argv[1:])
