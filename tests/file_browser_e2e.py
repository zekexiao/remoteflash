"""Loopback end-to-end check of the file browser: a real host plus the FFI client.

Covers the root view, directory listing, download, upload into a chosen
directory, mkdir / rename / delete, parallel transfers, pause / resume and
cancel. Needs a desktop (the host captures the screen) and the built binaries.

Run with: python tests/file_browser_e2e.py build/win-release/bin
"""

import argparse
import ctypes
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

EXE = ".exe" if os.name == "nt" else ""

STATE_NAMES = {0: "queued", 1: "active", 2: "paused", 3: "done", 4: "failed", 5: "cancelled"}
DONE, FAILED, CANCELLED = 3, 4, 5


class TransferInfo(ctypes.Structure):
    _fields_ = [
        ("id", ctypes.c_uint32),
        ("download", ctypes.c_int32),
        ("state", ctypes.c_int32),
        ("fail", ctypes.c_int32),
        ("size", ctypes.c_uint64),
        ("done", ctypes.c_uint64),
    ]


def fail(message):
    print(f"FAIL: {message}", flush=True)
    raise SystemExit(1)


def check(condition, message):
    if not condition:
        fail(message)


class Ffi:
    def __init__(self, path):
        self.lib = ctypes.CDLL(str(path))
        handle = ctypes.c_void_p
        self.create = self.bind("rf_create", handle)
        self.destroy = self.bind("rf_destroy", None, handle)
        self.set_state_dir = self.bind("rf_set_state_dir", None, handle, ctypes.c_char_p)
        self.start = self.bind(
            "rf_start_v2", ctypes.c_int, handle, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_char_p,
            ctypes.c_char_p, ctypes.c_char_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
            ctypes.c_char_p, ctypes.c_int, ctypes.c_int, ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p)
        self.stop = self.bind("rf_stop", None, handle)
        self.state = self.bind("rf_state", ctypes.c_int, handle)
        self.host_key_prompt = self.bind("rf_host_key_prompt", ctypes.c_void_p, handle)
        self.respond_host_key = self.bind("rf_respond_host_key", None, handle, ctypes.c_int)
        self.free_string = self.bind("rf_free_string", None, ctypes.c_void_p)
        self.request_dir_list = self.bind("rf_request_dir_list", ctypes.c_uint32, handle, ctypes.c_char_p)
        self.dir_list_pop = self.bind("rf_dir_list_pop", ctypes.c_int, handle, ctypes.POINTER(ctypes.c_uint32),
                                      ctypes.POINTER(ctypes.c_int), ctypes.c_char_p, ctypes.c_int)
        self.dir_list_entry = self.bind("rf_dir_list_entry", ctypes.c_int, handle, ctypes.c_int, ctypes.c_char_p,
                                        ctypes.c_int, ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_uint64),
                                        ctypes.POINTER(ctypes.c_uint64))
        self.transfer_count = self.bind("rf_transfer_count", ctypes.c_int, handle)
        self.transfer_info = self.bind("rf_transfer_info", ctypes.c_int, handle, ctypes.c_int,
                                       ctypes.POINTER(TransferInfo), ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p,
                                       ctypes.c_int, ctypes.c_char_p, ctypes.c_int)
        self.start_upload = self.bind("rf_start_upload", ctypes.c_uint32, handle, ctypes.c_char_p, ctypes.c_char_p)
        self.start_download = self.bind("rf_start_download", ctypes.c_uint32, handle, ctypes.c_char_p,
                                        ctypes.c_char_p)
        self.pause = self.bind("rf_pause_transfer", ctypes.c_int, handle, ctypes.c_uint32)
        self.resume = self.bind("rf_resume_transfer", ctypes.c_int, handle, ctypes.c_uint32)
        self.cancel = self.bind("rf_cancel_transfer", ctypes.c_int, handle, ctypes.c_uint32)
        self.request_delete = self.bind("rf_request_delete", ctypes.c_uint32, handle, ctypes.c_char_p)
        self.request_rename = self.bind("rf_request_rename", ctypes.c_uint32, handle, ctypes.c_char_p,
                                        ctypes.c_char_p)
        self.request_mkdir = self.bind("rf_request_mkdir", ctypes.c_uint32, handle, ctypes.c_char_p)
        self.fetch_op = self.bind("rf_fetch_file_op_result", ctypes.c_int, handle, ctypes.POINTER(ctypes.c_uint32),
                                  ctypes.POINTER(ctypes.c_int))

    def bind(self, name, result, *args):
        fn = getattr(self.lib, name)
        fn.restype = result
        fn.argtypes = args
        return fn

    def take_string(self, pointer):
        if not pointer:
            return None
        try:
            return ctypes.cast(pointer, ctypes.c_char_p).value.decode("utf-8", "replace")
        finally:
            self.free_string(pointer)


def wait_for(predicate, timeout, what):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        # An empty listing is a valid answer, so only None means "not yet".
        if value is not None:
            return value
        time.sleep(0.02)
    fail(f"timed out waiting for {what}")


class Client:
    def __init__(self, ffi, host, port, password, state_dir):
        self.ffi = ffi
        self.handle = ffi.create()
        check(self.handle, "rf_create returned null")
        ffi.set_state_dir(self.handle, str(state_dir).encode())
        started = ffi.start(self.handle, host.encode(), port, password.encode(), b"", b"", b"", None, 0, 0, 0, 0,
                            None, 0, 0, None, 1, b"")
        check(started == 1, f"rf_start_v2 returned {started}")

    def close(self):
        self.ffi.stop(self.handle)
        self.ffi.destroy(self.handle)

    def wait_active(self, timeout=40):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            prompt = self.ffi.take_string(self.ffi.host_key_prompt(self.handle))
            if prompt:
                self.ffi.respond_host_key(self.handle, 1)  # pin the fingerprint on first contact
            if self.ffi.state(self.handle) & 1:
                return
            time.sleep(0.05)
        fail("session never activated")

    def listing(self, path, timeout=20):
        request = self.ffi.request_dir_list(self.handle, str(path).encode())
        check(request != 0, f"rf_request_dir_list({path!r}) returned 0")
        request_id = ctypes.c_uint32()
        status = ctypes.c_int()
        buffer = ctypes.create_string_buffer(4096)
        count = wait_for(lambda: (lambda n: n if n >= 0 else None)(
            self.ffi.dir_list_pop(self.handle, ctypes.byref(request_id), ctypes.byref(status), buffer, len(buffer))),
            timeout, f"listing of {path!r}")
        check(request_id.value == request, f"listing id {request_id.value} != request {request}")
        entries = []
        name = ctypes.create_string_buffer(1024)
        for index in range(count):
            kind = ctypes.c_int()
            size = ctypes.c_uint64()
            mtime = ctypes.c_uint64()
            filled = self.ffi.dir_list_entry(self.handle, index, name, len(name), ctypes.byref(kind),
                                             ctypes.byref(size), ctypes.byref(mtime))
            check(filled == 1, f"rf_dir_list_entry({index}) returned {filled}")
            entries.append({"name": name.value.decode("utf-8", "replace"), "type": kind.value, "size": size.value,
                            "mtime": mtime.value})
        return status.value, buffer.value.decode("utf-8", "replace"), entries

    def transfer(self, transfer_id):
        count = self.ffi.transfer_count(self.handle)
        info = TransferInfo()
        name = ctypes.create_string_buffer(1024)
        local = ctypes.create_string_buffer(4096)
        remote = ctypes.create_string_buffer(4096)
        for index in range(count):
            if self.ffi.transfer_info(self.handle, index, ctypes.byref(info), name, len(name), local, len(local),
                                      remote, len(remote)) != 1:
                continue
            if info.id == transfer_id:
                return {"id": info.id, "download": bool(info.download), "state": info.state, "fail": info.fail,
                        "size": info.size, "done": info.done, "name": name.value.decode("utf-8", "replace")}
        return None

    def wait_transfer(self, transfer_id, states=(DONE,), timeout=120):
        def reached():
            row = self.transfer(transfer_id)
            if row is None:
                return None
            if row["state"] in (DONE, FAILED, CANCELLED) and row["state"] not in states:
                fail(f"transfer {transfer_id} ended as {STATE_NAMES[row['state']]} (fail {row['fail']})")
            return row if row["state"] in states else None

        return wait_for(reached, timeout, f"transfer {transfer_id} to reach {states}")

    def file_op(self, request, timeout=20):
        check(request != 0, "file operation was not queued")
        request_id = ctypes.c_uint32()
        status = ctypes.c_int()

        def got():
            if self.ffi.fetch_op(self.handle, ctypes.byref(request_id), ctypes.byref(status)) != 1:
                return None
            return (request_id.value, status.value) if request_id.value == request else None

        return wait_for(got, timeout, f"file operation {request}")


def start_host(binary, port, password, state_dir):
    log = Path(state_dir) / "host.log"
    with open(log, "w", encoding="utf-8", errors="replace") as stream:
        process = subprocess.Popen(
            [str(binary / ("remoteflash_host" + EXE)), "--server-mode", "direct-ip", "--port", str(port),
             "--password", password, "--state-dir", str(state_dir), "--no-harden-state"],
            # The host treats a closed stdin pipe as "the owner died" and stops,
            # so it gets a pipe that stays open for the whole run.
            stdin=subprocess.PIPE, stdout=stream, stderr=subprocess.STDOUT)
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        if process.poll() is not None:
            fail(f"host exited with {process.returncode}:\n{log.read_text(encoding='utf-8', errors='replace')}")
        if "listening on UDP" in log.read_text(encoding="utf-8", errors="replace"):
            return process, log
        time.sleep(0.1)
    process.kill()
    fail(f"host never listened:\n{log.read_text(encoding='utf-8', errors='replace')}")


def write_file(path, size, seed=7):
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = bytes((seed + i * 31) % 251 for i in range(min(size, 4096)))
    with open(path, "wb") as stream:
        written = 0
        while written < size:
            chunk = payload[: min(len(payload), size - written)]
            stream.write(chunk)
            written += len(chunk)


def read_bytes(path):
    return Path(path).read_bytes()


def names(entries):
    return {entry["name"]: entry for entry in entries}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bin", type=Path, help="directory with remoteflash_host and the FFI library")
    parser.add_argument("--port", type=int, default=47960)
    parser.add_argument("--password", default="abc123")
    args = parser.parse_args()

    ffi_path = args.bin / ("remoteflash_ffi.dll" if os.name == "nt" else "libremoteflash_ffi.so")
    check(ffi_path.exists(), f"missing FFI library: {ffi_path}")

    with tempfile.TemporaryDirectory(prefix="rf-browser-") as workspace:
        root = Path(workspace)
        host_state = root / "host-state"
        client_state = root / "client-state"
        remote = root / "remote"
        local = root / "local"
        for directory in (host_state, client_state, remote, local):
            directory.mkdir(parents=True, exist_ok=True)

        host, host_log = start_host(args.bin, args.port, args.password, host_state)
        client = None
        passed = False
        try:
            client = Client(Ffi(ffi_path), "127.0.0.1", args.port, args.password, client_state)
            client.wait_active()
            print("session active", flush=True)

            # Root view: drive letters on Windows, "/" elsewhere.
            status, path, entries = client.listing("")
            check(status == 0 and entries, f"root listing failed (status {status}, {len(entries)} entries)")
            print(f"root view: {len(entries)} entries, path {path!r}", flush=True)

            # Directory listing: types, sizes, nested directories.
            write_file(remote / "hello.txt", 11)
            write_file(remote / "big.bin", 200_000, seed=3)
            (remote / "sub").mkdir()
            write_file(remote / "sub" / "nested.txt", 1234, seed=11)
            status, listed_path, entries = client.listing(remote)
            check(status == 0, f"listing status {status}")
            check(Path(listed_path) == remote.resolve(), f"canonical path {listed_path!r} != {remote}")
            table = names(entries)
            check(table["hello.txt"]["type"] == 1 and table["hello.txt"]["size"] == 11, "hello.txt entry wrong")
            check(table["big.bin"]["type"] == 1 and table["big.bin"]["size"] == 200_000, "big.bin entry wrong")
            check(table["sub"]["type"] == 2, "sub is not reported as a directory")
            status, _, entries = client.listing(remote / "sub")
            check(status == 0 and "nested.txt" in names(entries), "nested listing wrong")
            status, _, _ = client.listing(remote / "hello.txt")
            check(status == 3, f"listing a file must answer NotADirectory (3), got {status}")
            print("listing ok", flush=True)

            # Download: small and multi-chunk files.
            for name in ("hello.txt", "big.bin"):
                target = local / name
                transfer = client.ffi.start_download(client.handle, str(remote / name).encode(), str(target).encode())
                check(transfer != 0, f"start_download({name}) returned 0")
                row = client.wait_transfer(transfer)
                check(row["size"] == (remote / name).stat().st_size, f"{name} size mismatch")
                check(read_bytes(target) == read_bytes(remote / name), f"{name} content mismatch")
            print("download ok", flush=True)

            # Upload into a chosen directory (not the default receive directory).
            source = local / "upload.bin"
            write_file(source, 150_000, seed=5)
            transfer = client.ffi.start_upload(client.handle, str(source).encode(), str(remote / "sub").encode())
            check(transfer != 0, "start_upload returned 0")
            client.wait_transfer(transfer)
            check(read_bytes(remote / "sub" / "upload.bin") == read_bytes(source), "uploaded content mismatch")
            print("upload ok", flush=True)

            # Non-ASCII local paths use UTF-8 end to end.
            unicode_source = local / "上传-测试.bin"
            write_file(unicode_source, 4097, seed=21)
            transfer = client.ffi.start_upload(client.handle, str(unicode_source).encode("utf-8"),
                                               str(remote / "sub").encode("utf-8"))
            check(transfer != 0, "start_upload with a non-ASCII local path returned 0")
            client.wait_transfer(transfer)
            check(read_bytes(remote / "sub" / "上传-测试.bin") == read_bytes(unicode_source),
                  "non-ASCII upload content mismatch")

            unicode_dir = local / "本地目录"
            unicode_dir.mkdir()
            unicode_target = unicode_dir / "下载-结果.bin"
            transfer = client.ffi.start_download(client.handle, str(remote / "hello.txt").encode("utf-8"),
                                                 str(unicode_target).encode("utf-8"))
            check(transfer != 0, "start_download with a non-ASCII local path returned 0")
            client.wait_transfer(transfer)
            check(read_bytes(unicode_target) == read_bytes(remote / "hello.txt"), "non-ASCII download content mismatch")
            check(not Path(str(unicode_target) + ".part").exists(), "non-ASCII download left a .part file")
            print("non-ASCII local paths ok", flush=True)

            # Host-side file operations.
            _, status = client.file_op(client.ffi.request_mkdir(client.handle, str(remote / "sub" / "newdir").encode()))
            check(status == 0 and (remote / "sub" / "newdir").is_dir(), f"mkdir status {status}")
            _, status = client.file_op(client.ffi.request_rename(client.handle,
                                                                str(remote / "sub" / "nested.txt").encode(),
                                                                b"renamed.txt"))
            check(status == 0 and (remote / "sub" / "renamed.txt").exists(), f"rename status {status}")
            _, status = client.file_op(client.ffi.request_rename(client.handle,
                                                                str(remote / "sub" / "renamed.txt").encode(),
                                                                b"upload.bin"))
            check(status == 4, f"rename onto an existing name must answer Exists (4), got {status}")
            _, status = client.file_op(client.ffi.request_delete(client.handle,
                                                                str(remote / "sub" / "renamed.txt").encode()))
            check(status == 0 and not (remote / "sub" / "renamed.txt").exists(), f"delete status {status}")
            _, status = client.file_op(client.ffi.request_delete(client.handle, str(remote / "sub").encode()))
            check(status == 3, f"deleting a non-empty directory must answer NotEmpty (3), got {status}")
            _, status = client.file_op(client.ffi.request_delete(client.handle, str(remote / "sub" / "newdir").encode()))
            check(status == 0, f"delete of an empty directory status {status}")
            print("file operations ok", flush=True)

            # Parallel transfers: three downloads and one upload at once.
            transfers = []
            for index in range(3):
                target = local / f"parallel-{index}.bin"
                transfers.append(client.ffi.start_download(client.handle, str(remote / "big.bin").encode(),
                                                           str(target).encode()))
            transfers.append(client.ffi.start_upload(client.handle, str(source).encode(), str(remote).encode()))
            for transfer in transfers:
                client.wait_transfer(transfer)
            for index in range(3):
                check(read_bytes(local / f"parallel-{index}.bin") == read_bytes(remote / "big.bin"),
                      f"parallel download {index} mismatch")
            check(read_bytes(remote / "upload.bin") == read_bytes(source), "parallel upload mismatch")
            print("parallel ok", flush=True)

            # Pause and resume a large download.
            write_file(remote / "large.bin", 12 * 1024 * 1024, seed=9)
            target = local / "large.bin"
            transfer = client.ffi.start_download(client.handle, str(remote / "large.bin").encode(),
                                                 str(target).encode())
            wait_for(lambda: (lambda row: row if row and 0 < row["done"] < row["size"] else None)(
                client.transfer(transfer)), 60, "partial progress on the large download")
            check(client.ffi.pause(client.handle, transfer) == 1, "pause returned 0")
            paused = client.wait_transfer(transfer, states=(2,), timeout=10)
            time.sleep(0.5)
            still = client.transfer(transfer)
            check(still["state"] == 2 and still["done"] == paused["done"], "paused transfer kept moving")
            check(client.ffi.resume(client.handle, transfer) == 1, "resume returned 0")
            client.wait_transfer(transfer)
            check(read_bytes(target) == read_bytes(remote / "large.bin"), "resumed download mismatch")
            print("pause/resume ok", flush=True)

            # Cancel an upload: the host drops the partial file.
            huge = local / "huge.bin"
            with open(huge, "wb") as stream:
                stream.truncate(256 * 1024 * 1024)  # sparse; the client reads zeros
            transfer = client.ffi.start_upload(client.handle, str(huge).encode(), str(remote / "sub").encode())
            wait_for(lambda: (lambda row: row if row and row["state"] == 1 and row["done"] > 0 else None)(
                client.transfer(transfer)), 30, "the huge upload to make progress")
            check(client.ffi.cancel(client.handle, transfer) == 1, "cancel returned 0")
            client.wait_transfer(transfer, states=(CANCELLED,), timeout=20)
            leftovers = [entry for entry in names(client.listing(remote / "sub")[2]) if "huge" in entry]
            check(not leftovers, f"cancelled upload left {leftovers} behind")
            print("cancel ok", flush=True)

            print("file browser e2e passed", flush=True)
            passed = True
            return 0
        finally:
            if client is not None:
                client.close()
            host.terminate()
            try:
                host.wait(timeout=10)
            except subprocess.TimeoutExpired:
                host.kill()
            if not passed:
                print("--- host log (file browser) ---", flush=True)
                text = host_log.read_text(encoding="utf-8", errors="replace")
                interesting = [line for line in text.splitlines()
                               if "DBG" in line or "file browser" in line or "dirlist" in line]
                print("\n".join(interesting[-80:]) or "(no file browser lines)", flush=True)
                print("--- host log tail ---", flush=True)
                print(text[-2000:], flush=True)


if __name__ == "__main__":
    sys.exit(main())
