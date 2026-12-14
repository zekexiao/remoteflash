"""Verify policy propagation to an enrolled host without issuing another certificate."""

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


def main():
    with relay_fixture('resource-policy') as (bin_dir, temp, stack):
        relay, public, private = relay_ports_n(3)
        key = secrets.token_hex(16)
        start_master(stack, bin_dir, temp, port=relay, public_port=public, admin_port=private, admin_key=key)
        issuer = base64.b64decode((Path(temp) / 'account' / 'account.pub').read_bytes())
        api, console = 'http://' + loopback(public), 'http://' + loopback(private)
        account = EnterpriseAccount(api, console, key, f'policy-{secrets.token_hex(6)}@example.com')
        account.create_user()
        user = {'Authorization': 'Bearer ' + account.sign_in()}
        identity = HostIdentity(bin_dir)
        device, cert, claim = account.enroll(identity.public)
        assert len(cert) == 138 and cert[0] == 2 and identity.verify(cert, issuer)
        credential = {'device_id': device, 'refresh_token': claim['refresh_token'],
                      'host_key': base64.b64encode(identity.public).decode()}
        endpoint = api + '/v1/account/entitlements'
        assert http_json(endpoint, accept_error=True)[0] == 401
        assert http_json(endpoint, headers={'Authorization': 'Bearer ' + claim['refresh_token']},
                         accept_error=True)[0] == 401
        url = console + '/v1/admin/plans'
        admin = {'X-Admin-Key': key}
        public_plan = {'id': 'studio', 'name': 'Studio', 'description': 'For teams',
                       'color': '#123456', 'sortOrder': 7, 'durationDays': 30}
        for plan_id, enabled, visible in [('studio', True, True), ('private', True, False), ('retired', False, True)]:
            entry = {**public_plan, 'id': plan_id, 'enabled': enabled, 'isPublic': visible,
                     'limits': {'relayFps': 60}, 'fallbackPlanId': 'free'}
            assert http_json(url, 'POST', {'action': 'save', 'plan': entry}, admin)[0] == 200

        def current_policy():
            _, me = http_json(endpoint, headers=user)
            _, host = http_json(api + '/v1/device/policy', 'POST', credential)
            assert 'availablePlans' not in host
            catalog = me['availablePlans']
            assert public_plan in catalog, catalog
            assert all(set(item) == set(public_plan) for item in catalog), catalog
            assert not {'private', 'retired'} & {item['id'] for item in catalog}, catalog
            policy = host['resourcePolicy']
            assert policy['planId'] == me['resourcePolicy']['planId']
            assert not host['allow_control'], 'resource updates must not grant control'
            for reply in (host, me):
                usage = reply['usage']
                assert set(usage) == {'sessions', 'usage', 'deliveries'}
                assert all(row == {} for row in usage['sessions'])
                assert all(set(row) <= {'date', 'seconds', 'relayBytes', 'reservedBytes'} for row in usage['usage'])
                assert all(set(row) <= {'status', 'sent', 'acknowledged'} for row in usage['deliveries'])
            return policy

        def receive_policy(sock):
            ack = read_record(sock)
            assert ack[:6] == b'TFR3\x02\x00' and len(ack) <= 1200
            payload = ack[6:]
            assert len(payload) == 293 and identity.verify(payload, issuer), 'policy must be signed by the deployment issuer'
            assert not identity.verify(bytes([payload[0] ^ 1]) + payload[1:], issuer)
            assert payload[:45] == b'RFP1' + device.encode() + identity.public
            serial, issued, expires = struct.unpack_from('<QQQ', payload, 45)
            assert serial > 0 and issued < expires
            relay_kbps, relay_fps = struct.unpack_from('<II', payload, 73 + 2 * 20)
            return serial, relay_kbps, relay_fps

        before = current_policy()
        register = b'TFR3\x01' + device.encode() + identity.public
        with connect(relay) as sock:
            sock.sendall(frame(identity.registration(register, cert)))
            first = receive_policy(sock)
            plan_id = 'test_' + secrets.token_hex(8)
            plan = {'id': plan_id, 'name': 'Custom test', 'enabled': True, 'revision': 0,
                    'limits': {'relayVideoKbps': 35500, 'sessionKbps': None, 'relayFps': 87,
                               'maxDevices': 1, 'maxOutgoing': 1}}
            save = {'action': 'save', 'plan': plan}
            assert http_json(url, 'POST', save, user, accept_error=True)[0] == 403
            assert http_json(url, 'POST', save, admin)[0] == 200
            assign = {'action': 'assign', 'planId': plan_id, 'userIds': [account.user_id]}
            assert http_json(url, 'POST', assign, admin)[0] == 200
            after = current_policy()
            assert after['planId'] == plan_id
            assert after['limits']['relayVideoKbps'] != before['limits']['relayVideoKbps']
            sock.settimeout(12)
            updated = receive_policy(sock)
            assert updated[0] > first[0] and updated[1:] == (35500, 87), updated
            receipt = b'TFR3\x3c' + device.encode() + struct.pack('<QB', updated[0], 0)
            sock.sendall(frame(identity.sign(receipt)))
            # Re-register using the original, unmodified identity certificate.
            sock.sendall(frame(identity.registration(register, cert)))
            assert receive_policy(sock) == updated
            stats = console + '/v1/admin/resources?userId=' + account.user_id + '&deviceId=' + device
            _, snapshot = http_json(stats, headers=admin)
            assert snapshot['resourcePolicy']['limits']['relayFps'] == 87
            confirmed = [row for row in snapshot['deliveries'] if row['serial'] == str(updated[0])]
            assert len(confirmed) == 1 and confirmed[0]['status'] == 0, confirmed
            # The same plan revision must still issue a new serial for a
            # device override. Replaying the old receipt must not confirm it.
            override = {'action': 'override', 'scope': 'device', 'targetId': device,
                        'limits': {'relayVideoKbps': 4500, 'relayFps': 30}}
            http_json(url, 'POST', override, admin)
            lowered = receive_policy(sock)
            assert lowered[0] > updated[0] and lowered[1:] == (4500, 30), lowered
            assert current_policy()['sources']['relayVideoKbps'] == 'device'
            sock.sendall(frame(identity.sign(receipt)))
            sock.sendall(frame(identity.registration(register, cert)))
            assert receive_policy(sock) == lowered
            _, snapshot = http_json(stats, headers=admin)
            pending = [row for row in snapshot['deliveries'] if row['serial'] == str(lowered[0])]
            assert len(pending) == 1 and pending[0].get('status') is None, pending
            # A clean disconnect must make a single-seat subscription usable
            # immediately, without waiting for the signed lease to time out.
            controller = bytes(range(32))
            grant = account.grant(device, controller)
            session = grant[159:175].hex()
            release = api + f'/v2/session-grants/{session}/release'
            issue = api + f'/v2/devices/{device}/session-grants'
            request = {'controller_key': base64.b64encode(controller).decode()}
            assert http_json(release, 'POST', {}, accept_error=True)[0] == 401
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            for _ in range(2):
                assert http_json(release, 'POST', {}, user)[0] == 200
            assert http_json(issue, 'POST', {**request, 'session_id': session}, user, accept_error=True)[0] == 403
            # A release can beat the activation report. Every signed grant
            # remains reserved until the host confirms its termination.
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            delayed_active = identity.sign(b'TFR3\x3d' + device.encode() + bytes.fromhex(session) + struct.pack('<BQ', 1, int(time.time())))
            sock.sendall(frame(delayed_active))
            while True:
                notice = read_record(sock)
                if notice[4] == 2:
                    continue
                assert len(notice) == 103 and notice[:14] == b'TFR3\x3e' + device.encode()
                assert notice[30] == 0 and identity.verify(notice, issuer)
                if notice[14:30].hex() == session:
                    break
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            first_end = identity.sign(b'TFR3\x3d' + device.encode() + bytes.fromhex(session) + struct.pack('<BQ', 0, int(time.time())))
            sock.sendall(frame(first_end[:-1] + bytes([first_end[-1] ^ 1])))
            sock.sendall(frame(identity.sign(b'TFR3\x3d' + device.encode() + bytes.fromhex(session) + struct.pack('<BQ', 0, int(time.time()) - 60))))
            with connect(relay) as stranger:
                stranger.sendall(frame(first_end))
            sock.sendall(frame(identity.registration(register, cert)))
            while read_record(sock)[4] != 2:
                pass
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            sock.sendall(frame(first_end) + frame(identity.registration(register, cert)))
            while read_record(sock)[4] != 2:
                pass
            active_jti = account.grant(device, controller)[159:175]
            assert active_jti.hex() != session
            def state(active, when):
                return identity.sign(b'TFR3\x3d' + device.encode() + active_jti + struct.pack('<BQ', active, when))

            def barrier():
                # TCP ordering guarantees the preceding state was handled before this ACK.
                sock.sendall(frame(identity.registration(register, cert)))
                while True:
                    message = read_record(sock)
                    if message[4] == 2:
                        assert message[5] == 0 and identity.verify(message[6:], issuer)
                        return
                    assert message[4] == 62 and identity.verify(message, issuer)

            now = int(time.time())
            activate = state(1, now)
            sock.sendall(frame(activate))
            barrier()
            active_release = api + f'/v2/session-grants/{active_jti.hex()}/release'
            assert http_json(active_release, 'POST', {}, user)[0] == 200
            while True:
                notice = read_record(sock)
                if notice[4] == 2:
                    continue
                assert len(notice) == 103 and notice[:14] == b'TFR3\x3e' + device.encode()
                assert notice[30] == 0 and identity.verify(notice, issuer)
                assert abs(struct.unpack_from('<Q', notice, 31)[0] - time.time()) <= 30
                if notice[14:30] == active_jti:
                    break
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            ended = state(0, now)
            sock.sendall(frame(ended[:-1] + bytes([ended[-1] ^ 1])))
            sock.sendall(frame(state(0, now - 1)))
            with connect(relay) as stranger:
                stranger.sendall(frame(ended))
            barrier()
            assert http_json(issue, 'POST', request, user, accept_error=True)[0] == 429
            sock.sendall(frame(ended) + frame(activate) + frame(ended))
            barrier()
            assert account.grant(device, controller)[159:175] != active_jti
            current_policy()
    print('RESOURCE POLICY E2E PASS')


if __name__ == '__main__':
    main()
