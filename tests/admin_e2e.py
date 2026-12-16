#!/usr/bin/env python3
"""The deployment console API: status, device bindings, user policy and audit.

The master is enterprise-only, so the console no longer manages signups,
enrollment codes or device shares: it manages one organization, its members,
the devices they enrolled through a registration link and the sessions the
control plane issued.
"""

import base64
import hashlib
import json
import os
import secrets
import socket
import struct
import time
import urllib.error
import urllib.request
from urllib.parse import urlencode

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, frame, http_json, loopback, read_record, relay_fixture,
    relay_ports_n, start_master,
)

MAGIC = b"TFR3"
REGISTER, REGISTER_ACK = 1, 2
ID_COLLISION = 2
ADMIN_KEY = "admin-test"
DEPLOYMENT_ID = "rf-admin-e2e"


def request(url, method="GET", body=None, header=None):
    return http_json(url, method, body, header, accept_error=True)


def sign_in_attempt(customer, email, password):
    """One password sign-in attempt through the browser flow."""
    status, start = http_json(customer + "/v1/signin/start", "POST", {}, accept_error=True)
    assert status == 200, start
    state = start["url"].split("state=", 1)[1]
    fields = {"state": state, "email": email, "password": password, "confirmation": start["confirmation"]}
    req = urllib.request.Request(customer + "/v1/signin", data=urlencode(fields).encode(),
                                 headers={"Content-Type": "application/x-www-form-urlencoded"})
    try:
        with urllib.request.urlopen(req, timeout=10) as response:
            return response.status
    except urllib.error.HTTPError as error:
        with error:
            error.read()
        return error.code


def check_http_contract(admin, auth, user_id):
    def check(path, method, status, expected, body=None, headers=None):
        req = urllib.request.Request(admin + path, data=body, method=method, headers=headers or {})
        try:
            response = urllib.request.urlopen(req, timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            assert response.code == status, (method, path, response.code, status)
            assert response.headers["X-Content-Type-Options"] == "nosniff", path
            assert "Allow" not in response.headers, path
            raw = response.read()
            if isinstance(expected, dict):
                assert response.headers["Content-Type"] == "application/json; charset=utf-8", path
                assert response.headers["Cache-Control"] == "no-store", path
                assert json.loads(raw) == expected, (path, raw)
            else:
                assert raw == expected, (path, raw)
                if raw:
                    assert response.headers["Content-Type"] == "text/plain; charset=utf-8", path

    unsupported = {"error": "method_not_allowed", "message": "请求方法不支持"}
    bad_json = {"error": "bad_json", "message": "请求体不是 JSON"}
    bad_body = {"error": "bad_request", "message": "请求体过大或为空"}
    check("/api/audit", "POST", 401, b"unauthorized\n")
    check("/api/audit", "POST", 405, b"method not allowed\n", headers=auth)
    check("/api/ws", "GET", 401, b"unauthorized\n")
    check("/api/ws", "POST", 401, b"unauthorized\n")
    check("/api/trends", "GET", 401, b"unauthorized\n")
    check("/api/forget-id", "POST", 400, bad_json, b"[]", auth)
    check("/api/forget-id", "POST", 400, bad_body, b" " * 4097, auth)
    check("/api/forget-id", "POST", 400, b"bad request\n", b'{"ID":"123456789","id":123456789}', auth)
    check("/api/forget-id", "POST", 404, b"id is not bound\n", b'{"id":"123456789"}', auth)
    check("/v1/admin/users", "PUT", 405, unsupported, headers=auth)
    check("/v1/admin/users", "POST", 403, {"error": "forbidden", "message": "管理员密钥无效"}, b"{}")
    # The self-service signup, enrollment, ticket and share routes are gone.
    for path in ("/Healthz", "/healthz/", "/v1/Devices", "/v1/devices/", "/v1/signup", "/v1/login",
                 "/v1/enrollments", "/v1/claim", "/v1/addressbook", "/v1/devices/123456789/ticket",
                 "/v1/devices/123456789/Ticket", "/v1/devices/123456789/ticket/",
                 "/v1/devices/123456789/share", "/v1/admin/shares/123456789/abcdef"):
        check(path, "GET", 404, b"")
    check("/v1/devices/123456789/ticket", "POST", 404, b"", b"{}")
    for action in ("UNKNOWN", ""):
        path = f"/v1/admin/users/{user_id}/{action}"
        check(path, "POST", 403, {"error": "forbidden", "message": "管理员密钥无效"})
        check(path, "POST", 400, bad_json, b"[]", auth)
        check(path, "POST", 404, b"", b"{}", auth)


def check_plan_assignment(events, user_id):
    records = [json.loads(event["detail"]) for event in events if event["kind"] == "plan"]
    matches = [row for row in records if row["action"] == "assign" and row["userIds"] == [user_id]]
    assert len(matches) == 1, records
    assignment = matches[0]
    assert assignment["operation"] and assignment["scope"] == "user", assignment
    assert any(sub["userId"] == user_id and sub["planId"] == "pro"
               for sub in assignment["subscriptions"]), assignment
    assert any(plan["id"] == "pro" and plan["revision"] > 0 and plan["limits"]["relayVideoKbps"] == 20000
               for plan in assignment["plans"]), assignment
    return assignment


class AdminWebSocket:
    """Minimal RFC 6455 text client for the private console WebSocket."""

    def __init__(self, port, protocols=(), origin=None, key_header=None):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
        nonce = base64.b64encode(os.urandom(16)).decode()
        lines = [
            "GET /api/ws HTTP/1.1",
            f"Host: 127.0.0.1:{port}",
            "Upgrade: websocket",
            "Connection: Upgrade",
            f"Sec-WebSocket-Key: {nonce}",
            "Sec-WebSocket-Version: 13",
        ]
        if protocols:
            lines.append("Sec-WebSocket-Protocol: " + ", ".join(protocols))
        if origin:
            lines.append("Origin: " + origin)
        if key_header:
            lines.append("X-Admin-Key: " + key_header)
        self.sock.sendall(("\r\n".join(lines) + "\r\n\r\n").encode())
        raw = b""
        while b"\r\n\r\n" not in raw:
            chunk = self.sock.recv(4096)
            if not chunk:
                break
            raw += chunk
        head, _, self.extra = raw.partition(b"\r\n\r\n")
        self.head = head.decode("latin-1")
        self.status = int(self.head.split(" ", 2)[1])
        if self.status == 101:
            expected = base64.b64encode(hashlib.sha1(
                (nonce + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
            assert expected in self.head, self.head

    def _read_exact(self, size):
        if len(self.extra) >= size:
            out, self.extra = self.extra[:size], self.extra[size:]
            return out
        data, self.extra = self.extra, b""
        while len(data) < size:
            chunk = self.sock.recv(size - len(data))
            if not chunk:
                raise EOFError("websocket closed")
            data += chunk
        return data

    def recv_json(self, timeout=4):
        self.sock.settimeout(timeout)
        while True:
            first, second = self._read_exact(2)
            opcode = first & 0x0f
            length = second & 0x7f
            if length == 126:
                length = struct.unpack(">H", self._read_exact(2))[0]
            elif length == 127:
                length = struct.unpack(">Q", self._read_exact(8))[0]
            mask = self._read_exact(4) if second & 0x80 else None
            payload = self._read_exact(length)
            if mask:
                payload = bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload))
            if opcode == 1:
                return json.loads(payload.decode())
            if opcode == 8:
                raise EOFError("websocket closed")
            if opcode == 9:
                continue

    def close(self):
        try:
            mask = os.urandom(4)
            self.sock.sendall(bytes([0x88, 0x80]) + mask)
        except OSError:
            pass
        self.sock.close()


def read_until(ws, predicate, timeout=5):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = ws.recv_json(max(0.1, deadline - time.monotonic()))
        if predicate(message):
            return message
    raise AssertionError("websocket message did not arrive")


def check_websocket(admin_port, customer, auth, user_id):
    token = "rf-key." + base64.urlsafe_b64encode(b"admin-test").decode().rstrip("=")
    # Cross-origin browser handshakes are rejected even with the admin key.
    wrong_origin = AdminWebSocket(admin_port, protocols=("rf-admin", token), origin="https://evil.example")
    try:
        assert wrong_origin.status == 403, wrong_origin.head
    finally:
        wrong_origin.sock.close()
    ws = AdminWebSocket(admin_port, protocols=("rf-admin", token), origin=f"http://127.0.0.1:{admin_port}")
    assert ws.status == 101, ws.head
    try:
        hello = ws.recv_json()
        assert hello["type"] == "hello" and "status" in hello and hello["status"]["bindings"] == 0, hello
        assert "audit" in hello and "stats" in hello, hello
        # An audited administrative action is pushed without waiting for a poll.
        action = request("http://127.0.0.1:%d/v1/admin/users/%s/status" % (admin_port, user_id), "POST",
                         {"status": "active"}, auth)
        assert action[0] == 200, action
        message = read_until(ws, lambda m: m.get("type") == "audit" and any(
            e.get("detail") == f"status {user_id}=active" for e in m.get("events", [])))
        assert any(e.get("id", 0) > 0 for e in message["events"]), message
        status, _ = request("http://127.0.0.1:%d/api/forwarders/drain" % admin_port, "POST",
                            {"endpoint": "127.0.0.1:47811", "draining": True}, auth)
        assert status == 200
        read_until(ws, lambda m: m.get("type") == "status" and
                   "127.0.0.1:47811" in m.get("status", {}).get("drainingForwarders", []))
        status, _ = request("http://127.0.0.1:%d/api/forwarders/drain" % admin_port, "POST",
                            {"endpoint": "127.0.0.1:47811", "draining": False}, auth)
        assert status == 200
    finally:
        ws.close()
    status, _ = request(customer + "/api/ws")
    assert status == 404, status


def check_trends_and_billing(admin, customer, auth, user_id):
    status, body = request(admin + "/api/trends?days=7", header=auth)
    assert status == 200 and len(body["buckets"]) == 7, body
    assert body["timezone"] == "UTC" and body["semantics"]["relayBytes"], body
    today = body["buckets"][-1]
    assert today["users"] >= 0 and today["failedLogins"] >= 1 and today["blockedLogins"] >= 1, today
    status, body = request(customer + "/api/trends", header=auth)
    assert status == 404, status

    rates = {"currency": "usd", "plans": {"free": {
        "dailySubscriptionMicros": 0, "sessionSecondMicros": 0, "relayByteMicros": 0, "fileByteMicros": 0}}}
    status, _ = request(admin + "/v1/admin/billing/rates", "POST", rates)
    assert status == 403, status
    status, saved = request(admin + "/v1/admin/billing/rates", "POST", rates, auth)
    assert status == 200 and saved["currency"] == "USD" and saved["configured"], saved
    status, loaded = request(admin + "/v1/admin/billing/rates", header=auth)
    assert status == 200 and loaded["plans"]["free"]["sessionSecondMicros"] == 0, loaded
    now = int(time.time())
    day = now // 86400
    period = {"userId": user_id, "periodStart": (day - 1) * 86400, "periodEnd": day * 86400}
    status, first = request(admin + "/v1/admin/billing/statements", "POST", period, auth)
    assert status == 200 and first["currency"] == "USD" and first["status"] == "open", first
    status, again = request(admin + "/v1/admin/billing/statements", "POST", period, auth)
    assert status == 200 and again["id"] == first["id"] and again["amountMicros"] == first["amountMicros"], again
    settle = {"externalRef": "admin-e2e-pay-1", "currency": "USD", "amountMicros": first["amountMicros"]}
    status, wrong = request(admin + f"/v1/admin/billing/statements/{first['id']}/settle", "POST",
                            {**settle, "amountMicros": settle["amountMicros"] + 1}, auth)
    assert status == 409, (status, wrong)
    status, settled = request(admin + f"/v1/admin/billing/statements/{first['id']}/settle", "POST", settle, auth)
    assert status == 200 and settled["status"] == "settled" and settled["externalRef"] == settle["externalRef"], settled
    status, replay = request(admin + f"/v1/admin/billing/statements/{first['id']}/settle", "POST", settle, auth)
    assert status == 200 and replay["settledAt"] == settled["settledAt"], replay
    status, listed = request(admin + "/v1/admin/billing/statements?userId=" + user_id, header=auth)
    assert status == 200 and any(row["id"] == first["id"] for row in listed["statements"]), listed
    status, _ = request(admin + "/v1/admin/billing/statements", "POST", period)
    assert status == 403, status


def main() -> int:
    with relay_fixture("admin") as (bin_dir, temp, stack):
        relay_port, public_port, admin_port = relay_ports_n(3)
        launch_master = lambda: start_master(stack, bin_dir, temp, port=relay_port, admin_port=admin_port,
                                              public_port=public_port,
                                              deployment_id=DEPLOYMENT_ID, admin_key=ADMIN_KEY)
        master = launch_master()

        admin = "http://" + loopback(admin_port)
        customer = "http://" + loopback(public_port)
        auth = {"X-Admin-Key": ADMIN_KEY}
        with urllib.request.urlopen(admin + "/", timeout=10) as response:
            page = response.read().decode("utf-8")
            csp = response.headers.get("Content-Security-Policy", "")
        assert "remoteflash 控制台" in page and "/admin.js" in page and "/admin.css" in page
        assert "script-src 'self'" in csp and "unsafe-inline" not in csp, csp
        with urllib.request.urlopen(admin + "/admin.js", timeout=10) as response:
            assert response.status == 200
            assert "javascript" in response.headers.get("Content-Type", "")
        with urllib.request.urlopen(admin + "/admin.css", timeout=10) as response:
            assert response.status == 200
            assert "text/css" in response.headers.get("Content-Type", "")
        status, body = request(admin + "/api/status", header=auth)
        assert status == 200 and "uptimeSeconds" in body, (status, body)
        assert body["hostsUdp"] == [] and body["hostsTcp"] == [], body
        assert body["forwardersUdp"] == [] and body["forwardersTcp"] == [], body
        assert body["accountConfigured"] is True, body
        assert body["createUsers"] is True, body
        assert body["enterpriseSessions"] is True, body
        status, _ = request(admin + "/api/status")
        assert status == 401, status

        # The console creates the organization's administrator.
        email = f"admin-e2e-{int(time.time())}@example.com"
        account = EnterpriseAccount(customer, admin, ADMIN_KEY, email, "password123")
        created = account.create_user()
        user_id = created["user"]["id"]
        org = created["org"]
        assert created["role"] == "admin" and len(org) == 32, created
        account.sign_in()
        identity = HostIdentity(bin_dir)
        device_id, cert, _ = account.enroll(identity.public)
        assert len(cert) == 138 and cert[0] == 2, 'expected a v2 identity-only certificate'
        check_http_contract(admin, auth, user_id)
        check_websocket(admin_port, customer, auth, user_id)

        base = MAGIC + bytes([REGISTER]) + device_id.encode() + identity.public
        ack_header = MAGIC + bytes([REGISTER_ACK])
        with socket.create_connection(("127.0.0.1", relay_port), timeout=5) as host:
            host.sendall(frame(identity.registration(base, cert)))
            ack = read_record(host)
            assert ack[:5] == ack_header and ack[5] == 0, ack.hex()
            assert 6 + 64 < len(ack) <= 1200, 'missing signed resource policy or oversized registration reply'
            status, body = request(admin + "/api/status", header=auth)
            assert status == 200 and body["bindings"] == 1, (status, body)
            status, _ = request(admin + "/api/forget-id", "POST", {"id": device_id}, auth)
            assert status == 200, status
            status, body = request(admin + "/api/status", header=auth)
            assert status == 200 and body["bindings"] == 0, (status, body)

        # The same certificate re-establishes the binding on a new connection.
        # The master may still be removing the old TCP registration.
        deadline = time.monotonic() + 5
        with socket.create_connection(("127.0.0.1", relay_port), timeout=5) as host:
            while True:
                host.sendall(frame(identity.registration(base, cert)))
                ack = read_record(host)
                assert ack[:5] == ack_header and len(ack) >= 6, ack.hex()
                if ack[5] == 0:
                    break
                assert ack[5] == ID_COLLISION and time.monotonic() < deadline, ack.hex()
                time.sleep(0.05)
            status, body = request(admin + "/api/status", header=auth)
            assert status == 200 and body["bindings"] == 1, (status, body)

        # The console lists the members and the devices they enrolled.
        status, body = request(admin + "/v1/admin/users", header=auth)
        assert status == 200 and any(u["email"] == email for u in body["users"]), (status, body)
        assert any(d["device_id"] == device_id for d in body["devices"]), body
        status, _ = request(admin + f"/v1/admin/users/{user_id}/plan", "POST", {"plan": "pro"}, auth)
        assert status == 200, status
        status, body = request(admin + "/v1/admin/users", header=auth)
        assert next(u for u in body["users"] if u["id"] == user_id)["plan"] == "pro", body

        # Query the complete persisted operation while this ordinary user's
        # token is still valid, so a revoked token cannot mask an auth bug.
        status, audit = request(admin + "/api/audit", header=auth)
        assert status == 200, (status, audit)
        operation = check_plan_assignment(audit["events"], user_id)
        operation_url = admin + "/v1/admin/audit/operations/" + operation["operation"]
        status, operation_event = request(operation_url, header=auth)
        assert status == 200 and operation_event["kind"] == "plan", (status, operation_event)
        assert json.loads(operation_event["detail"]) == operation
        status, _ = request(operation_url)
        assert status == 403, status
        status, _ = request(operation_url, header={"Authorization": "Bearer " + account.token})
        assert status == 403, status
        status, _ = request(admin + "/v1/admin/audit/operations/" + secrets.token_hex(16), header=auth)
        assert status == 404, status
        status, _ = request(admin + "/v1/admin/audit/operations/not-an-operation", header=auth)
        assert status == 404, status

        # A password reset revokes the session the console handed out.
        status, _ = request(admin + f"/v1/admin/users/{user_id}/password", "POST",
                            {"password": "new-password-123"}, auth)
        assert status == 200, status
        status, _ = request(customer + "/v1/me", header={"Authorization": "Bearer " + account.token})
        assert status == 401, status

        # Wrong passwords are throttled by the master, not left to a proxy.
        for _ in range(5):
            status = sign_in_attempt(customer, email, "wrong-password")
        assert status == 429, status
        status = sign_in_attempt(customer, email, "password123")
        assert status == 429, status
        check_trends_and_billing(admin, customer, auth, user_id)

        status, _ = request(admin + f"/v1/admin/users/{user_id}/status", "POST",
                            {"status": "disabled"}, auth)
        assert status == 200, status
        status, body = request(admin + "/v1/admin/users", header=auth)
        assert next(u for u in body["users"] if u["id"] == user_id)["status"] == "disabled", body
        status, _ = request(admin + f"/v1/admin/devices/{device_id}", "DELETE", header=auth)
        assert status == 200, status
        status, body = request(admin + "/v1/admin/users", header=auth)
        assert not any(d["device_id"] == device_id for d in body["devices"]), body

        # A deleted device's certificate is rejected even though its signature
        # still verifies: the master consults the account revocation cutoff.
        host = socket.create_connection(("127.0.0.1", relay_port), timeout=5)
        host.sendall(frame(identity.registration(base, cert)))
        assert read_record(host)[5] == 4, "deleted device certificate accepted"
        host.close()

        # The audit trail records the admin mutations and is protected by the
        # same admin key.
        status, body = request(admin + "/api/audit", header=auth)
        assert status == 200, status
        kinds = {event["kind"] for event in body["events"]}
        assert {"login_blocked", "admin", "plan"} <= kinds, kinds
        details = " ".join(event["detail"] for event in body["events"])
        assignment = check_plan_assignment(body["events"], user_id)
        assert f"reset-password {user_id}" in details, details
        status, body = request(admin + "/api/audit?limit=1", header=auth)
        assert status == 200 and len(body["events"]) == 1, body
        status, _ = request(admin + "/api/audit")
        assert status == 401, status

        # Account rows and audit events live in PostgreSQL and survive a restart.
        master.terminate()
        master.wait(timeout=10)
        launch_master()
        status, body = request(admin + "/v1/admin/users", header=auth)
        assert status == 200, status
        user = next(u for u in body["users"] if u["id"] == user_id)
        assert user["plan"] == "pro" and user["status"] == "disabled", user
        status, body = request(admin + "/api/audit", header=auth)
        assert status == 200, status
        assert check_plan_assignment(body["events"], user_id) == assignment
        status, reloaded_operation = request(operation_url, header=auth)
        assert status == 200 and reloaded_operation == operation_event, (status, reloaded_operation)
        print("ADMIN E2E PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
