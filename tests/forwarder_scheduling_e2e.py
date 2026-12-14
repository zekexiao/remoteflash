#!/usr/bin/env python3
"""One master, two forwarders: region/load-aware choice, drain toggle and /healthz."""

import hashlib
import hmac
import select
import socket
import struct
import time

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, account_auth, connect, frame, http_json, loopback, read_record,
    relay_fixture, relay_ports_n, start_forwarder, start_master,
)

MAGIC = b"TFR3"
REGISTER, REGISTER_ACK, LOOKUP, REPLY, BIND = 1, 2, 3, 4, 10
SECRET = "scheduling-secret"
ADMIN_KEY = "test-admin"
DEPLOYMENT_ID = "rf-forwarder-scheduling"


def wait(what, check, timeout=15):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = check()
        if value:
            return value
        time.sleep(0.2)
    raise SystemExit("timed out waiting for " + what)


def main():
    relay_port, public_port, admin_port, fwd_sh, fwd_bj = relay_ports_n(5)
    admin = "http://" + loopback(admin_port)
    with relay_fixture("forwarder-scheduling") as (bin_dir, temp, stack):
        start_master(stack, bin_dir, temp, "--regions", "sh=127.0.0.0/8", port=relay_port,
                     admin_port=admin_port, public_port=public_port,
                     deployment_id=DEPLOYMENT_ID, admin_key=ADMIN_KEY, forwarder_secret=SECRET)
        start_forwarder(stack, bin_dir, port=fwd_sh, master_port=relay_port, secret=SECRET,
                        extra=["--region", "sh"], stderr=None)
        start_forwarder(stack, bin_dir, port=fwd_bj, master_port=relay_port, secret=SECRET,
                        extra=["--region", "bj"], stderr=None)

        def status():
            return http_json(admin + "/api/status", headers={"X-Admin-Key": ADMIN_KEY})[1]

        def nodes(kind="Tcp"):
            return {f["endpoint"]: f for f in status()["forwarders" + kind]}

        sh, bj = loopback(fwd_sh), loopback(fwd_bj)
        for kind in ("Udp", "Tcp"):
            seen = wait(kind + " forwarders", lambda: n if len(n := nodes(kind)) == 2 else None)
            assert seen[sh]["region"] == "sh" and seen[bj]["region"] == "bj", seen
            assert all(f["healthy"] and f["loadReported"] and not f["draining"] for f in seen.values()), seen
        print("both forwarders report region and load over udp and tcp")

        # A signed legacy prefix must never add an unmetered worker, even
        # when its v1 extension is authentic or a v2 signature is damaged.
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            udp.bind(("127.0.0.1", 0))
            port = udp.getsockname()[1]
            key = SECRET.encode()
            prefix = struct.pack("!H4s", port, socket.inet_aton("127.0.0.1")) + struct.pack("<Q", int(time.time()))
            base = prefix + hmac.digest(key, prefix, "sha256")
            v1 = base + b"\x01\x00\x00\x00"
            v2 = base + b"\x02\x00\x00\x00"
            for body in (base, v1 + hmac.digest(key, v1, "sha256"), v2 + bytes(32)):
                packet = MAGIC + b"\x08" + body
                udp.sendto(packet, ("127.0.0.1", relay_port))
                with connect(relay_port) as legacy:
                    legacy.sendall(frame(packet))
                    assert not legacy.recv(1), "legacy TCP worker not closed"
            assert set(nodes("Udp")) == set(nodes("Tcp")) == {sh, bj}
        print("base-only, v1 and unsigned v2 workers rejected on both transports")

        account = EnterpriseAccount("http://" + loopback(public_port), admin, ADMIN_KEY,
                                    f"scheduling-{int(time.time())}@example.com")
        account.create_user()
        account.sign_in()
        auth = {"X-Admin-Key": ADMIN_KEY}
        cap = 8000  # 64 decimal kbps, shared by both sessions
        code, result = http_json(admin + "/v1/admin/plans", "POST", {
            "action": "override", "scope": "user", "targetId": account.user_id,
            "limits": {"accountKbps": 64, "dailyRelayBytes": 100000}}, auth)
        assert code == 200, result
        identity = HostIdentity(bin_dir)
        device_id, cert, _ = account.enroll(identity.public)
        grant = account.grant(device_id, bytes(range(32)))

        host = stack.enter_context(connect(relay_port))
        base = MAGIC + bytes([REGISTER]) + device_id.encode() + identity.public
        host.sendall(frame(identity.registration(base, cert)))
        ack = read_record(host)
        assert ack[4] == REGISTER_ACK and ack[5] == 0, ack.hex()

        def lookup():
            with connect(relay_port) as client:
                client.sendall(frame(MAGIC + bytes([LOOKUP]) + device_id.encode() + account_auth(grant)))
                reply = read_record(client)
            assert reply[4] == REPLY and reply[5] == 0, reply.hex()
            token_key = hashlib.sha256(SECRET.encode()).digest()
            assert reply[22:54] == hmac.digest(token_key, b"RF-credit-v2:" + reply[6:22], "sha256")
            assert reply[22:54] != hmac.digest(token_key, reply[6:22], "sha256")
            offer = read_record(host)
            while offer[4] == REGISTER_ACK:  # periodic policy retry
                offer = read_record(host)
            assert offer[4] == 9 and offer[5:21] == reply[6:22], offer.hex()
            ip, port = reply[54:58], reply[58:60]
            return reply[6:54], f"{'.'.join(map(str, ip))}:{int.from_bytes(port, 'big')}"

        picks = [lookup()[1] for _ in range(4)]
        assert picks == [sh] * 4, picks
        print("lookups prefer the forwarder in the host and client region")

        def drain(endpoint, draining):
            code, body = http_json(admin + "/api/forwarders/drain", "POST",
                                   {"endpoint": endpoint, "draining": draining},
                                   {"X-Admin-Key": ADMIN_KEY})
            assert code == 200 and body == {"ok": True}, (code, body)

        drain(sh, True)
        assert nodes()[sh]["draining"] and nodes("Udp")[sh]["draining"]
        assert status()["drainingForwarders"] == [sh]
        token, endpoint = lookup()
        assert endpoint == bj, endpoint
        print("draining moves new pairings to the other forwarder")

        # A pairing on the bj forwarder shows up as reported load.
        a = stack.enter_context(connect(fwd_bj))
        b = stack.enter_context(connect(fwd_bj))
        for side in (a, b):
            side.sendall(frame(MAGIC + bytes([BIND]) + token))
        a.sendall(frame(b"\x01ping"))
        assert read_record(b) == b"\x01ping"
        wait("pairing load", lambda: nodes()[bj]["load"] == 1)
        a.close()
        b.close()
        # Only the forwarder's next hello can bring the load back to zero.
        wait("reported load", lambda: nodes()[bj]["load"] == 0)
        print("forwarder load follows its reported pairings")

        drain(bj, True)
        with connect(relay_port) as client:
            client.sendall(frame(MAGIC + bytes([LOOKUP]) + device_id.encode() + account_auth(grant)))
            reply = read_record(client)
        assert reply[4] == REPLY and reply[5] != 0, reply.hex()
        print("no pairing while every forwarder drains")
        drain(sh, False)
        drain(bj, False)
        assert lookup()[1] == sh
        code, _ = http_json(admin + "/api/forwarders/drain", "POST", {"endpoint": "nope", "draining": True},
                            {"X-Admin-Key": ADMIN_KEY}, accept_error=True)
        assert code == 400, code

        code, health = http_json(admin + "/healthz", accept_error=True)
        assert code == 200 and health["ok"], (code, health)
        assert {c["name"]: c["ok"] for c in health["checks"]} == {
            "database": True, "udp": True, "tcp": True, "sweeper": True}, health
        print("healthz reports database and discovery loops")

        def usage():
            rows = http_json(admin + "/v1/admin/resources?userId=" + account.user_id, headers=auth)[1]["usage"]
            return tuple(sum(row[field] for row in rows) for field in ("relayBytes", "reservedBytes"))

        wait("initial ping settlement", lambda: usage() == (5, 0))
        paths = []
        for index, (port, expected) in enumerate(((fwd_sh, sh), (fwd_bj, bj))):
            drain(sh, index == 1)
            grant = account.grant(device_id, bytes([index + 1]) * 32)
            token, endpoint = lookup()
            assert endpoint == expected, endpoint
            tx, rx = (stack.enter_context(connect(port)) for _ in range(2))
            for side in (tx, rx):
                side.sendall(frame(MAGIC + bytes([BIND]) + token))
            paths.append((tx, rx))

        payload = b"x" * 400
        target = 30 * len(payload)
        counts = {side: 0 for pair in paths for side in pair}
        start = time.monotonic()
        for tx, rx in paths:
            tx.sendall(frame(payload) * 30)
            rx.sendall(frame(payload) * 30)
        overlap = False
        while min(counts.values()) < target:
            ready, _, _ = select.select(list(counts), [], [], 0.25)
            for rx in ready:
                assert read_record(rx) == payload
                counts[rx] += len(payload)
            elapsed = time.monotonic() - start
            amounts = list(counts.values())
            # One 1200-byte bucket per worker. Check each prefix, not just
            # the final average (serial service would also pass that test).
            assert sum(amounts) <= cap * elapsed + 2400, (elapsed, amounts)
            overlap |= min(amounts) >= 1200 and max(amounts) < target
            assert elapsed < 16, (elapsed, amounts)
        assert overlap, amounts
        for tx, rx in paths:
            tx.close()
            rx.close()
        wait("both worker balances settled", lambda: usage() == (5 + 4 * target, 0))
        print(f"dual relay: {amounts} in {elapsed:.2f}s, billed/reserved={usage()}")

        # Leave fewer bytes than one record. The sender hits the quota pause
        # watermark, so cleanup must not depend on reading its EOF.
        total = usage()[0]
        code, result = http_json(admin + "/v1/admin/plans", "POST", {
            "action": "override", "scope": "user", "targetId": account.user_id,
            "limits": {"dailyRelayBytes": total + 300, "onExhausted": "deny"}}, auth)
        assert code == 200, result
        grant = account.grant(device_id, bytes([3]) * 32)
        token, endpoint = lookup()
        assert endpoint == bj
        with connect(fwd_bj) as tx, connect(fwd_bj) as rx:
            for side in (tx, rx):
                side.sendall(frame(MAGIC + bytes([BIND]) + token))
            tx.sendall(frame(b"x" * 1200) * 850)
            rx.settimeout(15)
            assert rx.recv(1) == b"", "quota-blocked stream forwarded data"
        wait("no orphaned tail credit", lambda: usage() == (total, 0))

        # Close the receive window while the opposite direction remains live.
        # Fill the relay write queue, then half-close the paused sender: its
        # EOF sits behind unread bytes and cannot be the cleanup mechanism.
        code, result = http_json(admin + "/v1/admin/plans", "POST", {
            "action": "override", "scope": "user", "targetId": account.user_id,
            "limits": {"sessionKbps": None, "accountKbps": None, "dailyRelayBytes": None}}, auth)
        assert code == 200, result
        grant = account.grant(device_id, bytes([4]) * 32)
        token, endpoint = lookup()
        assert endpoint == bj
        with connect(fwd_bj) as tx, socket.socket(socket.AF_INET, socket.SOCK_STREAM) as rx:
            rx.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024)
            rx.settimeout(3)
            rx.connect(("127.0.0.1", fwd_bj))
            for side in (tx, rx):
                side.sendall(frame(MAGIC + bytes([BIND]) + token))
            # Wait for both Binds to be processed before filling the paired write queue.
            rx.sendall(frame(b"paired"))
            assert read_record(tx) == b"paired"
            tx.setblocking(False)
            chunk = memoryview(frame(b"z" * 1200) * 128)
            filled = 0
            blocked_since = None
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                if select.select([], [tx], [], 0.2)[1]:
                    try:
                        filled += tx.send(chunk[filled % len(chunk):])
                        blocked_since = None
                    except BlockingIOError:
                        pass
                elif blocked_since is None:
                    blocked_since = time.monotonic()
                elif time.monotonic() - blocked_since >= 1:
                    break
            else:
                raise AssertionError(f"sender never stayed blocked after writing {filled} bytes")
            assert filled > 0
            tx.shutdown(socket.SHUT_WR)
            started = time.monotonic()
            reverse_bytes = 0
            end = started + 23
            next_ping = started
            while time.monotonic() < end:
                now = time.monotonic()
                if now >= next_ping:
                    try:
                        rx.sendall(frame(b"reverse-alive"))
                    except OSError:
                        pass
                    next_ping = now + 0.25
                if select.select([tx], [], [], 0.1)[0]:
                    try:
                        data = tx.recv(4096)
                    except ConnectionResetError:
                        data = b""
                    if not data:
                        break
                    reverse_bytes += len(data)
            else:
                raise AssertionError("stalled write survived reverse traffic")
            assert reverse_bytes > 0, "reverse direction never advanced"
        wait("stalled pair load removed", lambda: nodes()[bj]["load"] == 0)
        wait("stalled pair reservation settled", lambda: usage()[1] == 0)
        print(f"stalled receiver reclaimed in {time.monotonic() - started:.2f}s; reverse={reverse_bytes}")
        print("FORWARDER SCHEDULING E2E PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
