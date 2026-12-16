"""Verify the signed master FileBatchReply admission protocol end to end.

Two enrolled hosts share one account quota against a real master process.
Every FileBatchOpen/Active/Completed/Cancel report gets a master-signed reply
bound to device, batch id, direction and declared size. Rejected batches leave
no reservation and no batch row; two devices racing for the same remaining
quota admit only one.
"""

import base64
from pathlib import Path
import secrets
import struct
import time

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, connect, frame, http_json, loopback, read_record,
    relay_fixture, relay_ports_n, start_master,
)


REPORT = 63
REPLY = 64
ACCEPTED, REJECTED = 0, 1
REASON_QUOTA = 1


def report_packet(identity, device, batch, direction, state, declared, used):
    timestamp = int(time.time())
    body = (b"TFR3" + bytes([REPORT]) + device.encode() + batch +
            struct.pack("<BBQQQ", direction, state, declared, used, timestamp))
    assert len(body) == 56
    return identity.sign(body), timestamp


def wait_policy_or_reply(sock, register_only=False):
    sock.settimeout(5)
    while True:
        record = read_record(sock)
        assert len(record) >= 5 and record[:4] == b"TFR3", record[:16]
        if record[4] == 2:
            assert record[5] == 0, f"registration refused: {record[5]}"
            if register_only:
                return record
            continue
        if register_only:
            continue
        return record


def register_host(sock, identity, device, cert):
    base = b"TFR3\x01" + device.encode() + identity.public
    sock.sendall(frame(identity.registration(base, cert)))
    ack = wait_policy_or_reply(sock, register_only=True)
    assert len(ack) >= 6 and ack[4] == 2 and ack[5] == 0, ack[:8]


def send_and_reply(sock, identity, device, batch, direction, state, declared, used):
    packet, timestamp = report_packet(identity, device, batch, direction, state, declared, used)
    sock.sendall(frame(packet))
    return timestamp, wait_policy_or_reply(sock)


def parse_reply(record, issuer_verify):
    assert len(record) == 121 and record[4] == REPLY, (len(record), record[:8].hex())
    assert issuer_verify(record), "reply is not signed by the deployment issuer"
    return {
        "device": record[5:14].decode("ascii"),
        "batch": record[14:30],
        "direction": record[30],
        "decision": record[31],
        "reason": record[32],
        "declared": struct.unpack_from("<Q", record, 33)[0],
        "reportTimestamp": struct.unpack_from("<Q", record, 41)[0],
        "issued": struct.unpack_from("<Q", record, 49)[0],
    }


def main():
    with relay_fixture("file-admission") as (bin_dir, temp, stack):
        relay, public, private = relay_ports_n(3)
        key = secrets.token_hex(16)
        start_master(stack, bin_dir, temp, port=relay, public_port=public, admin_port=private,
                     deployment_id="file-admission-test", admin_key=key)
        issuer = base64.b64decode((Path(temp) / "account" / "account.pub").read_bytes())
        api = "http://" + loopback(public)
        console = "http://" + loopback(private)
        admin = {"X-Admin-Key": key}
        account = EnterpriseAccount(api, console, key, f"admission-{secrets.token_hex(6)}@example.com")
        created = account.create_user()
        token = account.sign_in()
        user = {"Authorization": "Bearer " + token}
        status, _ = http_json(console + "/v1/admin/plans", "POST", {
            "action": "override", "scope": "user", "targetId": account.user_id,
            "limits": {"dailyFileBytes": 500, "monthlyFileBytes": 500,
                       "maxFileBytes": 500, "maxBatchBytes": 500},
        }, admin)
        assert status == 200, status

        first_identity, second_identity = HostIdentity(bin_dir), HostIdentity(bin_dir)
        device1, cert1, _ = account.enroll(first_identity.public, name="admission-pc-1")
        device2, cert2, _ = account.enroll(second_identity.public, name="admission-pc-2")
        first, second = connect(relay), connect(relay)
        try:
            register_host(first, first_identity, device1, cert1)
            register_host(second, second_identity, device2, cert2)

            def issuer_verify(record):
                return first_identity.verify(record, issuer)

            def snapshot():
                status, body = http_json(console + "/v1/admin/resources?userId=" + account.user_id, headers=admin)
                assert status == 200, (status, body)
                usage = body.get("usage", [])
                return (sum(row.get("fileBytes", 0) for row in usage),
                        sum(row.get("fileReservedBytes", 0) for row in usage),
                        body.get("batches", []))

            batch_a = secrets.token_bytes(16)
            timestamp, record = send_and_reply(first, first_identity, device1, batch_a, 0, 0, 200, 0)
            reply = parse_reply(record, issuer_verify)
            assert reply["device"] == device1 and reply["batch"] == batch_a
            assert reply["direction"] == 0 and reply["declared"] == 200
            assert reply["decision"] == ACCEPTED and reply["reason"] == 0
            assert reply["reportTimestamp"] == timestamp and abs(reply["issued"] - time.time()) <= 30
            # A tampered reply copy is not accepted by the issuer check.
            forged = bytearray(record)
            forged[33] ^= 1
            assert not issuer_verify(bytes(forged))
            assert snapshot()[:2] == (0, 200)

            # Cumulative progress is idempotent; stale cumulative bytes are rejected.
            _, record = send_and_reply(first, first_identity, device1, batch_a, 0, 1, 200, 150)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            assert snapshot()[:2] == (150, 50)
            _, record = send_and_reply(first, first_identity, device1, batch_a, 0, 1, 200, 150)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            _, record = send_and_reply(first, first_identity, device1, batch_a, 0, 1, 200, 100)
            assert parse_reply(record, issuer_verify)["decision"] == REJECTED
            assert snapshot()[:2] == (150, 50)

            # The second device shares the account-wide remaining quota (300
            # bytes). Declaring 400 is rejected before it is recorded anywhere.
            batch_b = secrets.token_bytes(16)
            _, record = send_and_reply(second, second_identity, device2, batch_b, 0, 0, 400, 0)
            reply = parse_reply(record, issuer_verify)
            assert reply["device"] == device2 and reply["batch"] == batch_b
            assert reply["decision"] == REJECTED and reply["reason"] == REASON_QUOTA
            assert reply["declared"] == 400
            bytes_used, reserved, batches = snapshot()
            assert (bytes_used, reserved) == (150, 50)
            assert all(row["id"] != batch_b.hex() for row in batches)

            # Cancelling the first batch releases only its remaining reservation.
            _, record = send_and_reply(first, first_identity, device1, batch_a, 0, 3, 200, 150)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            assert snapshot()[:2] == (150, 0)

            # Two devices race for the same 300-byte request against 350 bytes
            # of remaining daily quota: exactly one can be admitted.
            race1, race2 = secrets.token_bytes(16), secrets.token_bytes(16)
            send1, ts1 = report_packet(first_identity, device1, race1, 0, 0, 300, 0)
            send2, ts2 = report_packet(second_identity, device2, race2, 0, 0, 300, 0)
            first.sendall(frame(send1))
            second.sendall(frame(send2))
            reply1 = parse_reply(wait_policy_or_reply(first), issuer_verify)
            reply2 = parse_reply(wait_policy_or_reply(second), issuer_verify)
            assert reply1["batch"] == race1 and reply2["batch"] == race2
            assert reply1["reportTimestamp"] == ts1 and reply2["reportTimestamp"] == ts2
            decisions = [reply1["decision"], reply2["decision"]]
            assert sorted(decisions) == [ACCEPTED, REJECTED]
            if reply1["decision"] == ACCEPTED:
                winner, loser = first_identity, second_identity
                winner_sock, loser_sock = first, second
                winner_device, loser_device = device1, device2
                winner_batch, loser_batch = race1, race2
                assert reply2["reason"] == REASON_QUOTA
            else:
                winner, loser = second_identity, first_identity
                winner_sock, loser_sock = second, first
                winner_device, loser_device = device2, device1
                winner_batch, loser_batch = race2, race1
                assert reply1["reason"] == REASON_QUOTA
            assert snapshot()[:2] == (150, 300)

            # Releasing the winner lets the rejected device's retry succeed;
            # completion then settles bytes and releases the rest.
            _, record = send_and_reply(winner_sock, winner, winner_device, winner_batch, 0, 3, 300, 0)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            _, record = send_and_reply(loser_sock, loser, loser_device, loser_batch, 0, 0, 300, 0)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            assert snapshot()[:2] == (150, 300)
            _, record = send_and_reply(loser_sock, loser, loser_device, loser_batch, 0, 2, 300, 300)
            assert parse_reply(record, issuer_verify)["decision"] == ACCEPTED
            bytes_used, reserved, batches = snapshot()
            assert (bytes_used, reserved) == (450, 0)
            row = next(b for b in batches if b["id"] == loser_batch.hex())
            assert row["state"] == "completed" and row["bytes"] == 300 and row["declared"] == 300

            # A signed report against an already closed batch still gets an
            # explicit signed rejection instead of silently mutating state.
            _, record = send_and_reply(loser_sock, loser, loser_device, loser_batch, 0, 1, 300, 0)
            assert parse_reply(record, issuer_verify)["decision"] == REJECTED
            assert snapshot()[:2] == (450, 0)
        finally:
            first.close()
            second.close()
    print("FILE ADMISSION E2E PASS (signed master replies, shared quota race, rejection and replay feedback)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
