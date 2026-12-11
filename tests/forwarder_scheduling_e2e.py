#!/usr/bin/env python3
"""One master, two forwarders: region/load-aware choice, drain toggle and /healthz."""

import time

from relay_test_identity import HostIdentity
from relay_test_support import (
    SKIP_RETURN_CODE, EnterpriseAccount, account_auth, connect, frame, http_json, loopback, read_record,
    relay_fixture, relay_ports_n, require_postgres, start_forwarder, start_master,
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
    postgres = require_postgres()
    if not postgres:
        return SKIP_RETURN_CODE
    relay_port, public_port, admin_port, fwd_sh, fwd_bj = relay_ports_n(5)
    admin = "http://" + loopback(admin_port)
    with relay_fixture("forwarder-scheduling") as (bin_dir, temp, stack):
        start_master(stack, bin_dir, temp, "--regions", "sh=127.0.0.0/8", port=relay_port,
                     admin_port=admin_port, public_port=public_port, postgres=postgres,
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

        account = EnterpriseAccount("http://" + loopback(public_port), admin, ADMIN_KEY,
                                    f"scheduling-{int(time.time())}@example.com")
        account.create_user()
        account.sign_in()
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
            read_record(host)  # PairOffer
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
        print("FORWARDER SCHEDULING E2E PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
