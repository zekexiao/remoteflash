"""TCP relay end-to-end: an enterprise host registers, a controller looks it up
and the forwarder pairs them.

The master only accepts a registration that carries a device certificate and
a session grant, so the test enrolls a computer through the account API first.
"""

import socket
import time
from concurrent.futures import ThreadPoolExecutor

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, account_auth, connect, frame, http_json, loopback, read_exact, read_record,
    relay_fixture, relay_ports_n, start_forwarder, start_master,
)

MAGIC = b'TFR3'
REGISTER, REGISTER_ACK, LOOKUP, REPLY, PAIROFFER, BIND = 1, 2, 3, 4, 9, 10
SECRET = "relay-tcp-secret"
ADMIN_KEY = "test-admin"
DEPLOYMENT_ID = "rf-relay-tcp"


def bind(token, mac=b""):
    return frame(MAGIC + bytes([BIND]) + token + mac)


def main():
    with relay_fixture("relay-tcp") as (bin_dir, temp, stack):
        relay_port, public_port, admin_port, forwarder_port = relay_ports_n(4)
        start_master(stack, bin_dir, temp, port=relay_port, admin_port=admin_port, public_port=public_port,
                     deployment_id=DEPLOYMENT_ID, admin_key=ADMIN_KEY,
                     forwarder_secret=SECRET)
        start_forwarder(stack, bin_dir, port=forwarder_port, master_port=relay_port, secret=SECRET)

        account = EnterpriseAccount("http://" + loopback(public_port), "http://" + loopback(admin_port),
                                    ADMIN_KEY, f"relay-tcp-{int(time.time())}@example.com")
        account.create_user()
        account.sign_in()
        # This test exercises backpressure with a 9.8 MB burst. Select explicit
        # unlimited resource limits so the fixture cannot consume its 30 s lease
        # waiting for the deployment's default plan rate limiter.
        plans = 'http://' + loopback(admin_port) + '/v1/admin/plans'
        admin = {'X-Admin-Key': ADMIN_KEY}
        policy_id = 'tcp_' + account.user_id
        http_json(plans, 'POST', {'action': 'save', 'plan': {
            'id': policy_id, 'name': 'TCP transport fixture', 'enabled': True,
            'limits': {'sessionKbps': None, 'accountKbps': None, 'organizationKbps': None,
                       'relayVideoKbps': None, 'dailyRelayBytes': None, 'monthlyRelayBytes': None,
                       'periodRelayBytes': None}}}, admin)
        http_json(plans, 'POST', {'action': 'assign', 'planId': policy_id,
                                  'userIds': [account.user_id]}, admin)
        identity = HostIdentity(bin_dir)
        device_id, cert, _ = account.enroll(identity.public)

        host = stack.enter_context(connect(relay_port))
        base = MAGIC + bytes([REGISTER]) + device_id.encode() + identity.public
        host.sendall(frame(identity.registration(base, cert)))
        ack = read_record(host)
        assert ack[:5] == MAGIC + bytes([REGISTER_ACK]) and ack[5] == 0, ack.hex()
        print('tcp register ok')

        # Wait for the forwarder's TCP announcement before pairing.
        grant = account.grant(device_id, bytes(range(32)))
        lookup = frame(MAGIC + bytes([LOOKUP]) + device_id.encode() + account_auth(grant))
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            cli = stack.enter_context(connect(relay_port))
            cli.sendall(lookup)
            r = read_record(cli)
            if r[4] == REPLY and r[5] == 0:
                break
            cli.close()
            time.sleep(0.3)
        else:
            raise SystemExit('lookup never succeeded (no tcp forwarder?)')
        assert r[:5] == MAGIC + bytes([REPLY]) and r[5] == 0
        assert len(r) == 92, len(r)
        token = r[6:22]
        token_mac = r[22:54]
        print('lookup ok, token', token.hex()[:16], '...')

        # host receives the PairOffer push on its registration connection
        offer = read_record(host)
        assert offer[4] == PAIROFFER and offer[5:21] == token and offer[21:53] == token_mac, offer.hex()
        assert len(offer) == 59, len(offer)
        print('pair offer pushed on tcp registration channel')

        # two outbound connections to the forwarder, Bind then echo
        f1 = stack.enter_context(connect(forwarder_port))
        f1.sendall(bind(token, token_mac))
        f2 = stack.enter_context(connect(forwarder_port))
        f2.sendall(bind(token, token_mac))
        f1.sendall(frame(b'\x01hello-through-relay'))
        got = read_record(f2)
        assert got == b'\x01hello-through-relay', got
        f2.sendall(frame(b'\x02back-again'))
        got = read_record(f1)
        assert got == b'\x02back-again', got
        print('tcp forwarding works both ways')

        # Let a slow reader build up pressure, then drain and verify the entire stream.
        burst = b"".join(frame(i.to_bytes(4, "little") + bytes(1196)) for i in range(8192))
        with ThreadPoolExecutor(max_workers=1) as pool:
            sender = pool.submit(f1.sendall, burst)
            time.sleep(0.1)
            assert read_exact(f2, len(burst)) == burst
            sender.result()

        # a bind without the master's token MAC is rejected
        bad = stack.enter_context(connect(forwarder_port))
        bad.sendall(bind(token))
        try:
            assert bad.recv(10) == b'', 'bind without the token mac was accepted'
            print('bind without the token mac rejected')
        except socket.timeout:
            raise SystemExit('forwarder did not close an unauthenticated bind')

        # third connection with the same token must be rejected (closed)
        f3 = stack.enter_context(connect(forwarder_port))
        f3.sendall(bind(token, token_mac))
        try:
            data = f3.recv(10)
            assert data == b'', 'third conn not closed'
            print('third connection rejected')
        except socket.timeout:
            raise SystemExit('third connection was not rejected')

        # closing one side must close the other
        f1.close()
        data = f2.recv(10)
        assert data == b'', 'peer not closed'
        print('paired teardown works')
        print('RELAY TCP E2E PASS')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
