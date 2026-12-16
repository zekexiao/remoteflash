#!/usr/bin/env python3
"""Runnable substitute for the two-device account sync acceptance.

Two simulated client sessions of the same account and a second organization
member exercise device-list visibility, group sharing, permission changes and
session-grant issuance/renewal/release against a real master process. It does
not claim to replace the physical-device check tracked in TODO.md.
"""

import base64
import secrets
import time

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, http_json, loopback, relay_fixture, relay_ports_n, start_master,
)


def main():
    with relay_fixture("account-sync") as (bin_dir, temp, stack):
        relay, public, private = relay_ports_n(3)
        admin_key = secrets.token_hex(16)
        start_master(stack, bin_dir, temp, port=relay, public_port=public, admin_port=private,
                     deployment_id="account-sync-test", admin_key=admin_key)
        api = "http://" + loopback(public)
        console = "http://" + loopback(private)
        admin = {"X-Admin-Key": admin_key}
        owner = EnterpriseAccount(api, console, admin_key, f"sync-owner-{secrets.token_hex(4)}@example.com")
        created = owner.create_user()
        org = created["org"]
        owner_token = owner.sign_in()
        # Two simulated signed-in devices of the same account.
        status, second = http_json(api + "/v1/signin/start", "POST", {})
        assert status == 200, second
        state = second["url"].split("state=", 1)[1]
        fields = {"state": state, "email": owner.email, "password": owner.password,
                  "confirmation": second["confirmation"]}
        import urllib.request
        from urllib.parse import urlencode
        req = urllib.request.Request(api + "/v1/signin", data=urlencode(fields).encode(),
                                     headers={"Content-Type": "application/x-www-form-urlencoded"})
        with urllib.request.urlopen(req, timeout=10) as response:
            assert response.status == 200
        status, login = http_json(api + "/v1/signin/poll", "POST", {"poll": second["poll"]})
        assert status == 200, login
        owner_second = login["token"]
        auth_owner = {"Authorization": "Bearer " + owner_token}
        auth_second = {"Authorization": "Bearer " + owner_second}

        def owner_devices(header):
            code, body = http_json(api + "/v1/devices", headers=header, accept_error=True)
            assert code == 200, (code, body)
            return {row["device_id"]: row for row in body["devices"]}

        assert owner_devices(auth_owner) == {} and owner_devices(auth_second) == {}
        identity = HostIdentity(bin_dir)
        device, cert, claim = owner.enroll(identity.public, name="office-pc")
        for header in (auth_owner, auth_second):
            devices = owner_devices(header)
            assert device in devices and devices[device]["owner"] is True, devices

        # Second member starts with no visibility; sharing arrives via a group.
        email_b = f"sync-member-{secrets.token_hex(4)}@example.com"
        status, member = http_json(console + "/v1/admin/users", "POST",
                                   {"email": email_b, "password": "member-password-123",
                                    "role": "member", "org": org}, admin, accept_error=True)
        assert status == 201, (status, member)
        member_id = member["user"]["id"]
        member_account = EnterpriseAccount(api, console, admin_key, email_b, "member-password-123")
        member_token = member_account.sign_in()
        auth_member = {"Authorization": "Bearer " + member_token}
        assert owner_devices(auth_member) == {}
        status, group = http_json(console + f"/admin/v1/orgs/{org}/groups/create", "POST",
                                  {"name": "shared"}, auth_owner, accept_error=True)
        assert status == 201, (status, group)
        group_id = group["id"]
        status, _ = http_json(console + f"/admin/v1/orgs/{org}/groups/{group_id}/members/{member_id}", "PUT",
                              {"state": "add"}, auth_owner, accept_error=True)
        assert status == 200
        status, _ = http_json(console + f"/admin/v1/orgs/{org}/devices/{device}/policy", "PUT",
                              {"group": group_id, "permission": "view"}, auth_owner, accept_error=True)
        assert status == 200
        shared = owner_devices(auth_member)
        assert shared[device]["permission"] == "view" and shared[device]["owner"] is False, shared
        status, _ = http_json(console + f"/admin/v1/orgs/{org}/devices/{device}/policy", "PUT",
                              {"group": group_id, "permission": "control"}, auth_owner, accept_error=True)
        assert status == 200
        shared = owner_devices(auth_member)
        assert shared[device]["permission"] == "control", shared

        # The shared member can obtain a session grant for the host.
        controller = secrets.token_bytes(32)
        status, body = http_json(api + f"/v2/devices/{device}/session-grants", "POST",
                                 {"controller_key": base64.b64encode(controller).decode()},
                                 auth_member, accept_error=True)
        assert status == 201, (status, body)
        grant = base64.b64decode(body["grant"])
        session_id = grant[159:175].hex()

        def sessions():
            code, snapshot = http_json(console + "/api/sessions", headers=admin, accept_error=True)
            assert code == 200, (code, snapshot)
            return {row["id"]: row for row in snapshot["sessions"]}

        def renew(session):
            return http_json(api + f"/v2/devices/{device}/session-grants", "POST",
                             {"controller_key": base64.b64encode(controller).decode(),
                              "session_id": session}, auth_member, accept_error=True)

        # Permission revocation is the real scenario: the shared device is
        # removed first, and the already issued lease cannot be renewed.
        status, _ = http_json(console + f"/admin/v1/orgs/{org}/devices/{device}/policy", "PUT",
                              {"group": group_id, "permission": "none"}, auth_owner, accept_error=True)
        assert status == 200
        assert device not in owner_devices(auth_member)
        assert device in owner_devices(auth_second)
        assert sessions()[session_id]["revoked"] is True
        status, body = renew(session_id)
        assert status == 403, (status, body)

        # Revoking immediately restoring the grant must not resurrect the old
        # lease or its signed grant; a new session gets a new lease id.
        status, _ = http_json(console + f"/admin/v1/orgs/{org}/devices/{device}/policy", "PUT",
                              {"group": group_id, "permission": "control"}, auth_owner, accept_error=True)
        assert status == 200
        assert device in owner_devices(auth_member)
        assert sessions()[session_id]["revoked"] is True
        status, body = renew(session_id)
        assert status == 403, (status, body)
        status, body = http_json(api + f"/v2/devices/{device}/session-grants", "POST",
                                 {"controller_key": base64.b64encode(controller).decode()},
                                 auth_member, accept_error=True)
        assert status == 201, (status, body)
        fresh = base64.b64decode(body["grant"])
        fresh_id = fresh[159:175].hex()
        assert fresh_id != session_id
        assert sessions()[fresh_id]["revoked"] is False
        status, body = renew(fresh_id)
        assert status == 201 and base64.b64decode(body["grant"])[159:175].hex() == fresh_id
        status, _ = http_json(api + f"/v2/session-grants/{fresh_id}/release", "POST", {}, auth_member)
        assert status == 200

        # Lease expiry still terminates a signed grant even when the sharing is
        # left in place: shorten this account's maximum lease duration.
        status, _ = http_json(console + "/v1/admin/plans", "POST",
                              {"action": "override", "scope": "user", "targetId": member_id,
                               "limits": {"maxDurationSeconds": 2}}, admin, accept_error=True)
        assert status == 200, status
        status, body = http_json(api + f"/v2/devices/{device}/session-grants", "POST",
                                 {"controller_key": base64.b64encode(controller).decode()},
                                 auth_member, accept_error=True)
        assert status == 201, (status, body)
        short = base64.b64decode(body["grant"])
        short_id = short[159:175].hex()
        expires = int.from_bytes(short[151:159], "little")
        assert expires <= int(time.time()) + 3, expires
        assert sessions()[short_id]["revoked"] is False
        while time.time() <= expires + 0.5:
            time.sleep(0.1)
        assert short_id not in sessions()
        status, body = renew(short_id)
        assert status == 403, (status, body)
    print("ACCOUNT SYNC E2E PASS (simulated clients; physical two-device acceptance remains in TODO)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
