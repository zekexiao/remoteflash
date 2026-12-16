"""Managed-host file admission refusal check with a real host and FFI client.

The account quota is exhausted by a simulated second device, so the real
managed host accepts the client's local policy checks but its FileBatchOpen is
rejected by the master. The host must not create the upload file, must not emit
download data, and must return a reliable failure to the client. Finally a
cancelled pending admission and a master-unreachable timeout must also fail
closed without leaving files behind.

Needs an enrolled enterprise master, a forwarder and a desktop host capture.
"""

import base64
import ctypes
from pathlib import Path
import secrets
import socket
import struct
import subprocess
import sys
import threading
import time

from file_browser_e2e import (
    CANCELLED, DONE, FAILED, Ffi, TransferInfo, wait_for, write_file,
)
from relay_test_identity import HostIdentity
from relay_test_support import (
    EXE, EnterpriseAccount, connect, frame, http_json, loopback, master_environment,
    read_record, relay_fixture, relay_ports_n, start_forwarder, start_master, wait_port,
)


REPORT = 63
REPLY = 64


def report_packet(identity, device, batch, state, declared, used):
    body = (b"TFR3" + bytes([REPORT]) + device.encode() + batch +
            struct.pack("<BBQQQ", 0, state, declared, used, int(time.time())))
    return identity.sign(body)


def read_master_reply(sock, timeout=5):
    sock.settimeout(timeout)
    while True:
        record = read_record(sock)
        if len(record) == 121 and record[4] == REPLY:
            return record
        assert record[4] in (2, 62), record[:8].hex()


def transfer_row(ffi, handle, transfer_id):
    count = ffi.transfer_count(handle)
    info = TransferInfo()
    name = ctypes.create_string_buffer(1024)
    local = ctypes.create_string_buffer(4096)
    remote = ctypes.create_string_buffer(4096)
    for index in range(count):
        if ffi.transfer_info(handle, index, ctypes.byref(info), name, len(name), local, len(local),
                             remote, len(remote)) != 1:
            continue
        if info.id == transfer_id:
            return {"id": info.id, "download": bool(info.download), "state": info.state,
                    "fail": info.fail, "size": info.size, "done": info.done}
    return None


def wait_transfer_row(ffi, handle, transfer_id, states, timeout=20):
    return wait_for(lambda: (lambda row: row if row and row["state"] in states else None)(
        transfer_row(ffi, handle, transfer_id)), timeout, f"transfer {transfer_id} state {states}")


def bind_ffi(ffi):
    ptr, integer = ctypes.c_void_p, ctypes.c_int
    ffi.prepare = ffi.bind("rf_prepare_managed_controller", integer, ptr, ptr, integer)
    return ffi


class ReplyDropProxy:
    """Transparent framed TCP proxy that can drop master FileBatchReply records."""

    def __init__(self, target_port):
        self.listener = socket.socket()
        self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(8)
        self.listener.settimeout(0.2)
        self.port = self.listener.getsockname()[1]
        self.target_port = target_port
        self.drop_replies = False
        self.drop_next = 0
        self.dropped = 0
        self.closed = False
        self.thread = threading.Thread(target=self._accept, daemon=True)
        self.thread.start()

    def _accept(self):
        while not self.closed:
            try:
                client, _ = self.listener.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            try:
                upstream = socket.create_connection(("127.0.0.1", self.target_port), timeout=3)
            except OSError:
                client.close()
                continue
            for source, target, to_master in ((client, upstream, True), (upstream, client, False)):
                threading.Thread(target=self._pump, args=(source, target, to_master), daemon=True).start()

    def _pump(self, source, target, to_master):
        try:
            source.settimeout(None)
            while not self.closed:
                record = read_record(source)
                if (not to_master and len(record) >= 5 and record[4] == REPLY):
                    if self.drop_replies or self.drop_next > 0:
                        if not self.drop_replies:
                            self.drop_next -= 1
                        self.dropped += 1
                        continue
                target.sendall(frame(record))
        except (OSError, EOFError):
            pass
        finally:
            for sock in (source, target):
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                try:
                    sock.close()
                except OSError:
                    pass

    def close(self):
        self.closed = True
        try:
            self.listener.close()
        except OSError:
            pass


def main():
    with relay_fixture("file-admission-host") as (bin_dir, temp, stack):
        relay, public, admin_port, worker_port, host_port = relay_ports_n(5)
        key = secrets.token_hex(16)
        master = start_master(stack, bin_dir, temp, port=relay, public_port=public, admin_port=admin_port,
                              deployment_id="file-admission-host-test", admin_key=key,
                              forwarder_secret="test-worker")
        issuer = base64.b64decode((Path(temp) / "account" / "account.pub").read_bytes())
        api = "http://" + loopback(public)
        console = "http://" + loopback(admin_port)
        admin = {"X-Admin-Key": key}
        account = EnterpriseAccount(api, console, key, f"host-admission-{secrets.token_hex(6)}@example.com")
        account.create_user()
        account.sign_in()
        status, _ = http_json(console + "/v1/admin/plans", "POST", {
            "action": "override", "scope": "user", "targetId": account.user_id,
            "limits": {"dailyFileBytes": 1000, "monthlyFileBytes": 1000,
                       "maxFileBytes": 1000, "maxBatchBytes": 1000},
        }, admin)
        assert status == 200, status

        # A second enrolled host later consumes the remaining account quota
        # through the signed report/reply protocol.
        consumer_id = HostIdentity(bin_dir)
        consumer_device, consumer_cert, _ = account.enroll(consumer_id.public, name="quota-consumer")

        host_identity = HostIdentity(bin_dir)
        device, cert, _ = account.enroll(host_identity.public, name="real-host")
        controller = ctypes.create_string_buffer(32)

        forwarder = start_forwarder(stack, bin_dir, port=worker_port, master_port=relay,
                                    secret="test-worker", log=Path(temp) / "forwarder.log")
        wait_port(worker_port, forwarder)
        # The host registers and talks to the master through this proxy; the
        # forwarder keeps its own direct master connection for relay credits.
        proxy = ReplyDropProxy(relay)
        stack.callback(proxy.close)

        root = Path(temp)
        state, client_state, remote, local = (root / name for name in ("state", "client", "remote", "local"))
        for directory in (state, client_state, remote, local):
            directory.mkdir(parents=True, exist_ok=True)
        host_identity.write_host_key(state / "identity.key")
        (state / "account.cert").write_bytes(cert)
        host_log = state / "host.log"
        stream = open(host_log, "w", encoding="utf-8", errors="replace")
        host = subprocess.Popen([
            str(Path(bin_dir) / ("remoteflash_host" + EXE)), "--server-mode", "enterprise",
            "--port", str(host_port), "--relay", loopback(proxy.port), "--state-dir", str(state),
            "--id", device, "--issuer-key", issuer.hex(), "--deployment-id", "file-admission-host-test",
            "--no-harden-state",
        ], stdin=subprocess.PIPE, stdout=stream, stderr=subprocess.STDOUT)
        client = None
        passed = False
        try:
            wait_for(lambda: host.poll() is None and "listening on UDP" in host_log.read_text(
                encoding="utf-8", errors="replace"), 40, "managed host listening")

            ffi_path = Path(bin_dir) / ("remoteflash_ffi.dll" if sys.platform == "win32" else "libremoteflash_ffi.so")
            ffi = bind_ffi(Ffi(ffi_path))
            handle = ffi.create()
            assert handle, "rf_create failed"
            ffi.set_state_dir(handle, str(client_state).encode())
            assert ffi.prepare(handle, controller, 32), "rf_prepare_managed_controller failed"
            grant = account.grant(device, controller.raw)
            started = ffi.start(handle, b"", 0, b"", loopback(relay).encode(), b"", device.encode(),
                                grant, len(grant), 1, 0, 1, None, 0, 0, None, 3,
                                b"file-admission-host-test")
            assert started == 1, f"rf_start_v2 returned {started}"

            def active():
                prompt = ffi.take_string(ffi.host_key_prompt(handle))
                if prompt:
                    ffi.respond_host_key(handle, 1)
                return bool(ffi.state(handle) & 1)

            wait_for(active, 40, "managed client activation")
            client = ffi

            def snapshot():
                status, body = http_json(console + "/v1/admin/resources?userId=" + account.user_id,
                                         headers=admin)
                assert status == 200, (status, body)
                usage = body.get("usage", [])
                return (sum(row.get("fileBytes", 0) for row in usage),
                        sum(row.get("fileReservedBytes", 0) for row in usage), body.get("batches", []))

            # Accepted managed transfers wait for the master admission and
            # then transfer normally.
            write_file(remote / "secret.bin", 64, seed=4)
            accepted = local / "accepted.bin"
            write_file(accepted, 48, seed=9)
            transfer = ffi.start_upload(handle, str(accepted).encode(), str(remote).encode())
            assert transfer != 0, "start_upload returned 0"
            wait_transfer_row(ffi, handle, transfer, (DONE,))
            assert (remote / "accepted.bin").read_bytes() == accepted.read_bytes()
            target = local / "accepted-download.bin"
            transfer = ffi.start_download(handle, str(remote / "secret.bin").encode(), str(target).encode())
            assert transfer != 0, "start_download returned 0"
            wait_transfer_row(ffi, handle, transfer, (DONE,))
            assert target.read_bytes() == (remote / "secret.bin").read_bytes()
            assert snapshot()[:2] == (112, 0)

            # One lost master reply is recovered by the host's retry of the
            # same batch id before its deadline.
            proxy.drop_next = 1
            retry_source = local / "retry.bin"
            write_file(retry_source, 13, seed=12)
            transfer = ffi.start_upload(handle, str(retry_source).encode(), str(remote).encode())
            assert transfer != 0
            wait_transfer_row(ffi, handle, transfer, (DONE,))
            assert (remote / "retry.bin").read_bytes() == retry_source.read_bytes()
            assert proxy.dropped >= 1, proxy.dropped
            assert snapshot()[:2] == (125, 0)
            # Exhaust the shared account quota (1000 bytes) from a simulated
            # second device; the real host's own daily counter still has room.
            consumer = connect(relay)
            try:
                base = b"TFR3\x01" + consumer_device.encode() + consumer_id.public
                consumer.sendall(frame(consumer_id.registration(base, consumer_cert)))
                while True:
                    reg = read_record(consumer)
                    if reg[4] == 2:
                        assert reg[5] == 0, reg[:8]
                        break
                consumer_batch = secrets.token_bytes(16)
                for state, used in ((0, 0), (1, 875)):
                    consumer.sendall(frame(report_packet(consumer_id, consumer_device,
                                                         consumer_batch, state, 875, used)))
                    reply = read_master_reply(consumer)
                    assert reply[31] == 0, (state, reply[31], reply[32])
            finally:
                consumer.close()
            assert snapshot()[:2] == (1000, 0)

            write_file(remote / "deny.bin", 32, seed=4)
            source = local / "rejected.bin"
            write_file(source, 48, seed=9)

            # Upload admission is rejected by the master: no file appears.
            transfer = ffi.start_upload(handle, str(source).encode(), str(remote).encode())
            assert transfer != 0, "start_upload returned 0"
            row = wait_transfer_row(ffi, handle, transfer, (FAILED,))
            assert row["fail"] != 0, row
            assert not (remote / "rejected.bin").exists(), "rejected upload wrote a file"

            # Download admission is rejected by the master: no data is sent
            # and the client removes its empty .part placeholder.
            target = local / "denied-download.bin"
            transfer = ffi.start_download(handle, str(remote / "deny.bin").encode(), str(target).encode())
            assert transfer != 0, "start_download returned 0"
            row = wait_transfer_row(ffi, handle, transfer, (FAILED,))
            assert row["fail"] != 0, row
            assert not target.exists() and not Path(str(target) + ".part").exists()
            text = host_log.read_text(encoding="utf-8", errors="replace")
            assert "file browser: sending deny.bin" not in text

            # Drop all master replies while the real session/data path stays
            # up: retries run to timeout, feedback reaches the client and no
            # file is written.
            proxy.drop_replies = True
            timeout_source = local / "timeout.bin"
            write_file(timeout_source, 48, seed=3)
            transfer = ffi.start_upload(handle, str(timeout_source).encode(), str(remote).encode())
            assert transfer != 0
            row = wait_transfer_row(ffi, handle, transfer, (FAILED,), timeout=15)
            assert row["fail"] != 0, row
            assert proxy.dropped >= 2, proxy.dropped
            assert not (remote / "timeout.bin").exists()
            text = host_log.read_text(encoding="utf-8", errors="replace")
            assert "reason 4, timeout" in text or "reason 4" in text

            # Cancel a pending admission before its timeout: no file remains.
            cancel_source = local / "cancel.bin"
            write_file(cancel_source, 48, seed=2)
            transfer = ffi.start_upload(handle, str(cancel_source).encode(), str(remote).encode())
            assert transfer != 0
            time.sleep(0.4)
            assert ffi.cancel(handle, transfer) == 1
            wait_transfer_row(ffi, handle, transfer, (CANCELLED,), timeout=10)
            time.sleep(0.5)
            assert not (remote / "cancel.bin").exists()
            assert "file batch admission cancelled before decision" in host_log.read_text(
                encoding="utf-8", errors="replace")
            # Rejected, timed-out and cancelled attempts keep the settled
            # account usage unchanged and hold no open reservation.
            proxy.drop_replies = False
            time.sleep(0.3)
            assert snapshot()[:2] == (1000, 0)
            passed = True
            print("MANAGED HOST FILE ADMISSION E2E PASS (accepted/retry, rejected, timeout and cancel)",
                  flush=True)
        finally:
            if client is not None:
                client.stop(handle)
                client.destroy(handle)
            if host.poll() is None:
                host.terminate()
                try:
                    host.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    host.kill()
            stream.close()
            if not passed and host_log.exists():
                print(host_log.read_text(encoding="utf-8", errors="replace")[-4000:], file=sys.stderr)
            if Path(temp, "master.log").exists() and not passed:
                print(Path(temp, "master.log").read_text(encoding="utf-8", errors="replace")[-2000:],
                      file=sys.stderr)
        return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
