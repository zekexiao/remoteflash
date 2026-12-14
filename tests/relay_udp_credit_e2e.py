"""Exercise enterprise UDP credit on a live pairing, including policy changes."""

import hashlib
import hmac
import os
import secrets
import select
import socket
import subprocess
import time
from unittest.mock import patch

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, account_auth, http_json, loopback, relay_fixture,
    relay_ports_n, start_forwarder, start_master,
)

MAGIC = b'TFR3'
LOCAL = '127.0.0.1'


def main():
    with relay_fixture('udp-credit') as (bin_dir, temp, stack):
        relay, public, private, worker = relay_ports_n(4)
        secret = secrets.token_hex(16)
        key = secrets.token_hex(16)
        admin = 'http://' + loopback(private)
        auth = {'X-Admin-Key': key}
        # Force the fixture's temporary SQLite database even on PG test hosts.
        with patch.dict(os.environ, REMOTEFLASH_TEST_POSTGRES=''):
            start_master(stack, bin_dir, temp, port=relay, public_port=public, admin_port=private,
                         admin_key=key, forwarder_secret=secret)
        forwarder = start_forwarder(stack, bin_dir, port=worker, master_port=relay, secret=secret)
        account = EnterpriseAccount('http://' + loopback(public), admin, key,
                                    f'udp-{secrets.token_hex(8)}@example.com')
        account.create_user()
        account.sign_in()
        identity = HostIdentity(bin_dir)
        device, cert, _ = account.enroll(identity.public)

        def policy(enabled):
            code, body = http_json(admin + '/v1/admin/plans', 'POST', {
                'action': 'override', 'scope': 'user', 'targetId': account.user_id,
                'limits': {'relayEnabled': enabled, 'dailyRelayBytes': 8192, 'accountKbps': 64}}, auth)
            assert code == 200, body

        def usage():
            _, body = http_json(admin + '/v1/admin/resources?userId=' + account.user_id, headers=auth)
            return tuple(sum(row[field] for row in body['usage']) for field in ('relayBytes', 'reservedBytes'))

        def wait_for(check, name):
            end = time.monotonic() + 7
            while not check():
                assert time.monotonic() < end, (name, usage())
                try:
                    forwarder.wait(timeout=0.1)
                except subprocess.TimeoutExpired:
                    continue
                raise AssertionError('forwarder exited')

        def udp(port):
            sock = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
            sock.bind((LOCAL, 0))
            sock.connect((LOCAL, port))
            sock.settimeout(3)
            return sock

        policy(True)
        host, client = udp(relay), udp(relay)
        register = MAGIC + b'\x01' + device.encode() + identity.public
        host.send(identity.registration(register, cert))
        assert host.recv(1200).startswith(MAGIC + b'\x02\x00RFP1' + device.encode())
        wait_for(lambda: any(n['healthy'] and n['endpoint'] == loopback(worker)
                             for n in http_json(admin + '/api/status', headers=auth)[1]['forwardersUdp']), 'UDP hello')
        grant = account.grant(device, secrets.token_bytes(32))
        client.send(MAGIC + b'\x03' + device.encode() + account_auth(grant))
        reply = client.recv(1200)
        assert len(reply) == 92 and reply[:6] == MAGIC + b'\x04\x00', reply.hex()
        assert reply[54:60] == socket.inet_aton(LOCAL) + worker.to_bytes(2, 'big')
        token = reply[6:22]
        mac = hmac.digest(hashlib.sha256(secret.encode()).digest(), b'RF-credit-v2:' + token, 'sha256')
        assert reply[22:54] == mac
        offer = host.recv(1200)
        assert offer == MAGIC + b'\x09' + token + mac + reply[54:60], offer.hex()

        # Dedicated connected sockets exclude direct peer and master traffic.
        a, b = udp(worker), udp(worker)
        assert a.getsockname() != b.getsockname()
        for side in (a, b):
            side.send(MAGIC + b'\x0a' + token + mac)

        def transfer(tx, rx, payload):
            # Sending starts the credit request; the first datagram can be dropped.
            end = time.monotonic() + 4
            while time.monotonic() < end:
                tx.send(payload)
                if select.select([rx], [], [], 0.15)[0]:
                    assert rx.recv(1200) == payload
                    return
            raise AssertionError(('UDP credit timeout', usage()))

        up = b'controller>' + bytes(range(128))
        down = b'host>' + bytes(range(256))
        transfer(a, b, up)
        transfer(b, a, down)
        total = len(up) + len(down)
        wait_for(lambda: usage()[0] == total, 'bidirectional accounting')
        assert usage()[1] > 0
        policy(False)
        wait_for(lambda: usage() == (total, 0), 'withdraw outstanding credit')
        end = time.monotonic() + 1.5
        while time.monotonic() < end:
            a.send(b'blocked-a')
            b.send(b'blocked-b')
            assert not select.select([a, b], [], [], 0.15)[0], 'disabled relay still forwards'
        assert usage() == (total, 0)
        # Same pairing must recover: a dead process or expired lease is not a pass.
        policy(True)
        transfer(a, b, b'resumed')
        wait_for(lambda: usage()[0] == total + len(b'resumed'), 'resumed accounting')
        print(f'UDP CREDIT PASS: {total} bytes, denied both ways, resumed at {usage()[0]} bytes')


if __name__ == '__main__':
    main()
