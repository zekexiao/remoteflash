"""Drive actual OIDC discovery, PKCE exchange, token verification and organization RBAC."""

import base64
import ctypes
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from html import unescape
import os
from pathlib import Path
import re
import shutil
import socket
import sqlite3
import struct
import subprocess
import sys
import tempfile
from threading import Thread
from time import monotonic, sleep, time
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import Request, urlopen

from relay_test_identity import HostIdentity
from relay_test_support import EXE, http_json, loopback, master_environment, relay_fixture, relay_ports, start_forwarder, start_process, wait_port


def wait_for(check, label, seconds=8):
    deadline = monotonic() + seconds
    while monotonic() < deadline:
        if check():
            return
        sleep(0.04)
    raise AssertionError(f"timed out waiting for {label}")


def managed_session(api, root, stack, bin_dir, relay, host, claim, org, admin, viewer, device_policy, group):
    _, worker_port, host_port = relay_ports()
    worker_log, host_log = root / "worker.log", root / "host.log"
    worker = start_forwarder(stack, bin_dir, port=worker_port, master_port=relay, secret="test-worker", log=worker_log)
    wait_port(worker_port, worker)
    state = root / "state"
    state.mkdir()
    host.write_host_key(state / "identity.key")
    (state / "account.cert").write_bytes(base64.b64decode(claim["cert"]))
    issuer = api("/v1/meta", admin=False)[1]["issuer_key"]
    device = claim["device_id"]
    process = start_process(stack, [
        str(Path(bin_dir) / ("remoteflash_host" + EXE)), "--server-mode", "enterprise",
        "--port", str(host_port), "--relay", loopback(relay), "--state-dir", str(state), "--id", device,
        "--issuer-key", issuer, "--deployment-id", "enterprise-oidc-test",
    ], log=host_log, stdin=subprocess.DEVNULL)
    ffi = ctypes.CDLL(sys.argv[2])
    ptr, integer, string = ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p
    ffi.rf_create.restype = ptr
    ffi.rf_fill_media_info.argtypes = [ptr, ctypes.POINTER(ctypes.c_int64)]
    ffi.rf_fill_media_info.restype = integer
    ffi.rf_fill_media_info_v2.argtypes = [ptr, ctypes.POINTER(ctypes.c_int64), integer]
    ffi.rf_fill_media_info_v2.restype = integer
    ffi.rf_effective_allow.argtypes = [ptr]
    ffi.rf_effective_allow.restype = ctypes.c_uint32
    ffi.rf_start_v2.argtypes = [ptr, string, integer, string, string, string, string, ptr, integer,
                               integer, integer, integer, string, integer, integer, ptr, integer, string]
    for function in (ffi.rf_destroy, ffi.rf_stop, ffi.rf_state):
        function.argtypes = [ptr]
    for function in (ffi.rf_prepare_managed_controller, ffi.rf_set_account_ticket):
        function.argtypes = [ptr, ptr, integer]
    ffi.rf_set_state_dir.argtypes = [ptr, string]
    handle = ffi.rf_create()
    stack.callback(ffi.rf_destroy, handle)
    client_dir = state / "client"
    client_dir.mkdir()
    ffi.rf_set_state_dir(handle, os.fsencode(client_dir))
    controller = ctypes.create_string_buffer(32)
    target = f"/v2/devices/{device}/session-grants"

    def issue(token, session=""):
        return api(target, "POST", {"controller_key": base64.b64encode(controller.raw).decode(),
                                    "session_id": session}, token=token, admin=False)

    def grant(token, session=""):
        status, body = issue(token, session)
        assert status == 201, body
        return base64.b64decode(body["grant"])

    def start(ticket, tcp_only):
        assert ffi.rf_start_v2(handle, b"", 0, b"", loopback(relay).encode(), b"", device.encode(),
                               ticket, len(ticket), 1, 0, tcp_only, None, 0, 0, None, 3, b"enterprise-oidc-test")

    def lookup(ticket, wanted=device):
        packet = b"TFR3\x03" + wanted.encode() + struct.pack("<BQH", 2, int(time()), len(ticket)) + ticket
        with socket.socket(type=socket.SOCK_DGRAM) as udp:
            udp.settimeout(3)
            udp.sendto(packet, ("127.0.0.1", relay))
            return udp.recv(512)[5]

    def host_log_has(snippet):
        assert process.poll() is None, f"host exited: {host_log.read_text()}"
        return snippet in host_log.read_text()

    def live_policy():
        assert ffi.rf_state(handle) & 1, "control session disconnected during policy update"
        media = (ctypes.c_int64 * 6)()
        if not ffi.rf_fill_media_info_v2(handle, media, len(media)):
            return None
        return tuple(media), ffi.rf_effective_allow(handle)

    def override(limits):
        status, body = api("/v1/admin/plans", "POST", {
            "action": "override", "scope": "device", "targetId": device, "limits": limits,
        }, key=True)
        assert status == 200, (status, body)

    def confirm_host_status(sid, ended):
        # SQLite exposes the signed host report separately from admin revocation.
        # The single-seat admission check below runs against both databases.
        if os.environ.get("REMOTEFLASH_TEST_POSTGRES_OIDC"):
            return
        db = sqlite3.connect((root / "master.db").resolve().as_uri() + "?mode=ro", uri=True)
        try:
            def reported():
                return db.execute("SELECT host_active, host_ended FROM enterprise_session_leases "
                                  "WHERE id = ? AND device = ?", (sid, device)).fetchone() == (1, int(ended))
            wait_for(reported, f"signed host status (ended={ended})")
        finally:
            db.close()

    try:
        wait_for(lambda: host_log_has("@event relay registered"), "Enterprise host registration")
        # The discovery ticket of the self-service flow is gone: only a session
        # grant opens a lookup, and a password direct connection must not
        # bypass the managed session authorization.
        assert api(f"/v1/devices/{device}/ticket", "POST", {}, token=admin, admin=False)[0] == 404
        assert lookup(bytes(271)) == 4
        assert ffi.rf_start_v2(handle, b"127.0.0.1", host_port, b"test42", b"", b"", b"",
                               None, 0, 0, 0, 0, None, 0, 0, None, 1, None)
        wait_for(lambda: ffi.rf_state(handle) >> 8, "direct password rejection")
        assert not ffi.rf_state(handle) & 1
        ffi.rf_stop(handle)

        assert api(device_policy, "PUT", {"group": group, "permission": "view"}, token=admin)[0] == 200
        assert ffi.rf_prepare_managed_controller(handle, controller, 32)
        view = grant(viewer)
        assert lookup(view) == 0
        other_id = "123456789" if device != "123456789" else "987654321"
        assert lookup(view, other_id) == 4 and lookup(view[:-1] + bytes([view[-1] ^ 1])) == 4
        start(view, 0)
        wait_for(lambda: ffi.rf_state(handle) & 1, "passwordless view-only activation")
        assert host_log_has("effective allow 0x0")
        assert not host_log_has("@event password")
        view_sid = view[159:175].hex()
        confirm_host_status(view_sid, False)
        ffi.rf_stop(handle)
        # No client release: the signed end must invalidate this unexpired
        # JTI at discovery, before a second handshake even reaches the host.
        confirm_host_status(view_sid, True)
        wait_for(lambda: lookup(view) == 4, "discovery rejection of ended view JTI")
        assert issue(viewer, view_sid)[0] == 403
        assert time() < int.from_bytes(view[151:159], "little"), "view grant expired before replay check"
        assert not ffi.rf_state(handle) & 1

        assert ffi.rf_prepare_managed_controller(handle, controller, 32)
        control = grant(admin)
        start(control, 1)
        wait_for(lambda: ffi.rf_state(handle) & 1, "passwordless TCP control activation")
        assert host_log_has("effective allow 0x7f")
        sid = control[159:175].hex()
        old_expiry = int.from_bytes(control[151:159], "little")
        confirm_host_status(sid, False)
        # Leave ample time after the first deadline to distinguish revocation
        # from natural expiry of the newer ticket.
        wait_for(lambda: time() >= old_expiry - 12, "renewal interval", 22)
        renewed = grant(admin, sid)
        assert renewed[159:175] == control[159:175]
        new_expiry = int.from_bytes(renewed[151:159], "little")
        assert new_expiry > old_expiry + 12
        ffi.rf_set_account_ticket(handle, renewed, len(renewed))
        # Keep the same TCP session and JTI throughout. Read the actual host
        # ceilings, not the requested plan or the client's video statistics.
        wait_for(live_policy, "initial control MediaInfo")
        baseline = live_policy()
        (codecs, chroma, fps, mbps, kbps, options), allowed = baseline
        legacy = (ctypes.c_int64 * 6)(*([-1] * 6))
        assert not ffi.rf_fill_media_info_v2(handle, legacy, 4) and legacy[:] == [-1] * 6
        assert ffi.rf_fill_media_info(handle, legacy) and legacy[:] == [codecs, chroma, fps, mbps, -1, -1]
        keyboard = 1  # kCapKeyPhysical
        versioned_paste = 1 << 5  # kCapPasteVersioned also requires keyboard permission
        assert allowed & keyboard and allowed & versioned_paste and fps > 1 and mbps != 1 and kbps != 500 and options == 7, baseline
        reduced_fps = min(12, fps - 1)
        restricted = ((codecs, chroma, reduced_fps, 1, 500, 0), allowed & ~(keyboard | versioned_paste))

        def wait_policy(expected, label):
            try:
                wait_for(lambda: live_policy() == expected, label, 12)
            except AssertionError as error:
                raise AssertionError(f"{label}: expected {expected}, got {live_policy()}") from error

        try:
            override({"relayFps": reduced_fps, "relayVideoKbps": 500, "keyboard": False,
                      "originalResolution": False, "customQuality": False, "customFps": False})
            wait_policy(restricted, "live relay ceilings and keyboard revocation")
        finally:
            override({})  # remove the test device's override, restoring inheritance
        wait_policy(baseline, "live MediaInfo and effective allow restoration")
        wait_for(lambda: time() >= old_expiry + 1, "original lease deadline", 32)
        assert ffi.rf_state(handle) & 1
        assert lookup(control) == 4
        try:
            # Earlier fixture grants have now expired. The active JTI must be
            # the only occupant, and must remain counted until host confirmation.
            override({"maxPerDevice": 1})
            assert issue(admin)[0] == 429
            assert lookup(renewed) == 0 and ffi.rf_state(handle) & 1
            status, body = api(org + "/sessions/" + sid + "/revoke", "POST", {}, token=admin)
            assert status == 200, (status, body)
            assert issue(admin, sid)[0] == 403 and lookup(renewed) == 4
            wait_for(lambda: host_log_has("grant revoked by master"), "targeted host revocation")
            wait_for(lambda: not ffi.rf_state(handle) & 1, "client deactivation")
            confirm_host_status(sid, True)

            def seat_released():
                status, body = issue(admin)
                if status == 429:
                    return False
                assert status == 201, (status, body)
                replacement = base64.b64decode(body["grant"])[159:175].hex()
                assert len(replacement) == 32 and replacement != sid and time() < new_expiry
                assert api(f"/v2/session-grants/{replacement}/release", "POST", {}, token=admin, admin=False)[0] == 200
                return True

            wait_for(seat_released, "host-confirmed seat release before renewed lease expiry")
        finally:
            override({})
    except BaseException:
        print(host_log.read_text(), worker_log.read_text(), file=sys.stderr)
        raise
    finally:
        ffi.rf_stop(handle)
    print("Enterprise v6 passwordless UDP/TCP, view/control, replay rejection, renewal and live revocation passed")


def encoded(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def serve_issuer(stack, folder):
    key = Path(folder) / "issuer.pem"
    subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-out", str(key),
                    "-pkeyopt", "rsa_keygen_bits:2048"], check=True, capture_output=True)
    modulus = subprocess.check_output(["openssl", "rsa", "-in", str(key), "-noout", "-modulus"])
    key_set = {"keys": [{"kty": "RSA", "kid": "local-test", "alg": "RS256", "use": "sig",
                         "n": encoded(bytes.fromhex(modulus.decode().strip().split("=")[1])), "e": "AQAB"}]}
    codes = {}

    class Issuer(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def reply(self, value, status=200):
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(value).encode())

        def do_GET(self):
            if self.path == "/.well-known/openid-configuration":
                self.reply({"issuer": issuer, "authorization_endpoint": origin + "/authorize",
                            "token_endpoint": origin + "/token", "jwks_uri": origin + "/keys"})
            elif self.path == "/keys":
                self.reply(key_set)
            else:
                self.reply({}, 404)

        def do_POST(self):
            data = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
            entry = codes.pop(data.get("code", [""])[0], None)
            if self.path != "/token" or entry is None:
                self.reply({}, 400)
                return
            params, subject, overrides = entry
            if (data["grant_type"] != ["authorization_code"] or data["client_id"] != params["client_id"] or
                data["redirect_uri"] != params["redirect_uri"] or params["code_challenge_method"] != ["S256"] or
                encoded(hashlib.sha256(data["code_verifier"][0].encode()).digest()) != params["code_challenge"][0]):
                self.reply({}, 400)
                return
            claims = {"iss": issuer, "aud": "rf-client", "sub": subject, "iat": int(time()),
                      "exp": int(time()) + 60, "nonce": params["nonce"][0], **overrides}
            message = (encoded(b'{"alg":"RS256","kid":"local-test"}') + "." +
                       encoded(json.dumps(claims).encode())).encode()
            signature = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", str(key)], input=message)
            self.reply({"id_token": message.decode() + "." + encoded(signature)})

    server = ThreadingHTTPServer(("127.0.0.1", int(os.environ.get("REMOTEFLASH_TEST_OIDC_PORT", "47826"))), Issuer)
    origin = "http://" + loopback(server.server_port)
    issuer = origin + "/"
    stack.callback(server.server_close)
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    stack.callback(server.shutdown)
    return issuer, codes


def browser_callback(redirect, params, code):
    with urlopen(redirect + "?" + urlencode({"state": params["state"][0], "code": code}), timeout=5) as response:
        return re.search(r'name="approval" value="([^"]+)"', response.read().decode())[1]


def main():
    if shutil.which("openssl") is None:
        print("Requires openssl")
        return 77
    with relay_fixture("enterprise-oidc") as (bin_dir, temp, stack):
        issuer, codes = serve_issuer(stack, temp)
        relay, public_port, admin_port = relay_ports()
        customer, private = "http://" + loopback(public_port), "http://" + loopback(admin_port)
        redirect = customer + "/v1/oidc/callback"
        exe = Path(bin_dir) / "master" / ("remoteflash_master" + EXE)
        log = Path(temp) / "master.log"
        master = start_process(stack, [str(exe), "--deployment-id", "enterprise-oidc-test",
            "--port", str(relay), "--public-addr", loopback(public_port), "--admin-addr", loopback(admin_port),
            "--public-origin", customer, "--trusted-proxy", "127.0.0.1/32",
            "--account-dir", str(Path(temp) / "account"), "--forwarder-secret", "test-worker",
            "--admin-key", "test-admin", "--oidc-client", "rf-client"],
            log=log, env={**master_environment(temp, "REMOTEFLASH_TEST_POSTGRES_OIDC"),
                          "REMOTEFLASH_OIDC_ISSUER": issuer, "REMOTEFLASH_OIDC_CLIENT": "overridden-by-cli",
                          "REMOTEFLASH_OIDC_REDIRECT": redirect, "REMOTEFLASH_OIDC_ADMIN_ORIGIN": private})
        def api(path, method="GET", body=None, token=None, key=False, admin=True, extra=None):
            headers = extra or {}
            if token:
                headers["Authorization"] = "Bearer " + token
            if key:
                headers["X-Admin-Key"] = "test-admin"
            return http_json((private if admin else customer) + path, method, body, headers, accept_error=True)

        def begin(subject, browser=False, **overrides):
            endpoint = "/admin/v1/session/start" if browser else "/v1/signin/start"
            status, start = api(endpoint, "POST", {}, admin=browser, extra={"Origin": private})
            assert status == 200, start
            params = parse_qs(urlsplit(start["url"]).query)
            code = f"new-code-{begin.counter}"
            begin.counter += 1
            codes[code] = (params, subject, overrides)
            return start, params, code

        begin.counter = 1

        def approve(start, params, code):
            approval = browser_callback(redirect, params, code)
            body = urlencode({"approval": approval, "confirmation": start["confirmation"]}).encode()
            with urlopen(Request(redirect, data=body), timeout=5) as response:
                assert response.status == 200

        def login(subject):
            start, params, code = begin(subject)
            pending = Request(customer + "/v1/signin/poll", data=json.dumps({"poll": start["poll"]}).encode(),
                              headers={"Content-Type": "application/json"})
            with urlopen(pending, timeout=5) as response:
                assert response.status == 204
            approve(start, params, code)
            status, user = api("/v1/signin/poll", "POST", {"poll": start["poll"]}, admin=False)
            assert status == 200, user
            assert api("/v1/signin/poll", "POST", {"poll": start["poll"]}, admin=False)[0] == 401
            return user["token"]

        try:
            for port in (relay, public_port, admin_port):
                wait_port(port, master)
            with urlopen(private, timeout=5) as response:
                assert b'id="policy"' in response.read()
            with urlopen(private + "/enterprise.js", timeout=5) as response:
                javascript = response.read()
                assert b"refreshAudit" in javascript
            if shutil.which("node"):
                # Avoid waiting on a stdin pipe while Node starts on Windows CI.
                with tempfile.TemporaryFile() as script:
                    script.write(javascript)
                    script.seek(0)
                    subprocess.run(["node", str(Path(__file__).with_name("enterprise_console_test.cjs"))],
                                   stdin=script, check=True, timeout=30)
            assert api("/enterprise.js", admin=False)[0] == 404
            assert api("/v1/meta", admin=False)[1]["oidc"] is True
            settings_path = "/api/auth-settings"
            status, original = api(settings_path, key=True)
            assert status == 200 and original["mode"] == "oidc" and original["oidcConfigured"]
            mixed = {**original, "mode": "mixed", "emailPassword": True}
            assert api(settings_path, "POST", mixed, key=True)[0] in (200, 204)
            status, pending = api("/v1/signin/start", "POST", {}, admin=False)
            assert status == 200 and pending["url"].startswith("/v1/signin?state=")
            assert len(pending["confirmation"]) == 12 and len(pending["poll"]) == 43
            with urlopen(customer + pending["url"], timeout=5) as response:
                assert b'name="password"' in response.read()
            assert api(settings_path, "POST", original, key=True)[0] in (200, 204)
            assert api(pending["url"], admin=False)[0] in (401, 403, 404)
            assert api("/v1/login", "POST", {}, admin=False)[0] == 404
            assert api("/v1/oidc/start", "POST", {}, admin=False)[0] == 404
            assert api("/v1/oidc/poll", "POST", {}, admin=False)[0] == 404
            suffix = str(time()).replace(".", "-")
            def org(subject):
                status, result = api("/admin/v1/orgs", "POST",
                    {"name": subject, "email": subject + "@example.com", "subject": subject}, key=True)
                assert status == 201, result
                return "/admin/v1/orgs/" + result["id"]
            alice, bob, viewer = (label + suffix for label in ("alice", "bob", "viewer"))
            mine = org(alice)
            assert api("/admin/v1/orgs", "POST",
                       {"name": bob, "email": bob + "@example.com", "subject": alice}, key=True)[0] == 409
            other = org(bob)
            # The desktop keeps polling its original token while the browser
            # exchanges the separate IdP state and PKCE verifier.
            assert api(settings_path, "POST", mixed, key=True)[0] == 200
            assert api("/api/status", key=True)[1]["createUsers"]
            local = {"email": "local" + suffix + "@example.com", "password": "local-password", "role": "member"}
            status, error = api("/v1/admin/users", "POST", local, key=True)
            assert status == 400 and error["error"] == "org_required"
            org_id = other.rsplit("/", 1)[1]
            status, created = api("/v1/admin/users", "POST", {**local, "org": org_id}, key=True)
            assert status == 201 and created["org"] == org_id
            status, local_start = api("/v1/signin/start", "POST", {}, admin=False)
            assert status == 200
            local_state = parse_qs(urlsplit(local_start["url"]).query)["state"][0]
            password_form = urlencode({"state": local_state, "action": "password", "email": local["email"],
                                       "password": local["password"], "confirmation": local_start["confirmation"]})
            with urlopen(Request(customer + "/v1/signin", data=password_form.encode()), timeout=5) as response:
                assert b"Sign-in verified" in response.read()
            status, local_login = api("/v1/signin/poll", "POST", {"poll": local_start["poll"]}, admin=False)
            assert status == 200 and local_login["user"]["id"] == created["user"]["id"]
            status, choice = api("/v1/signin/start", "POST", {}, admin=False)
            assert status == 200
            state = parse_qs(urlsplit(choice["url"]).query)["state"][0]
            form = urlencode({"state": state, "action": "oidc"}).encode()
            with urlopen(Request(customer + "/v1/signin", data=form), timeout=5) as response:
                target = unescape(re.search(r'href="([^"]+)"', response.read().decode())[1])
            params = parse_qs(urlsplit(target).query)
            codes["mixed-login"] = (params, alice, {})
            approve(choice, params, "mixed-login")
            poll = {"poll": choice["poll"]}
            status, external = api("/v1/signin/poll", "POST", poll, admin=False)
            assert status == 200 and external["user"]["email"] == alice + "@example.com"
            assert api("/v1/signin/poll", "POST", poll, admin=False)[0] == 401
            assert api(settings_path, "POST", original, key=True)[0] == 200
            assert api("/v1/me", token=external["token"], admin=False)[0] == 401
            assert api("/v1/me", token=local_login["token"], admin=False)[0] == 401
            assert not api("/api/status", key=True)[1]["createUsers"]
            reset_path = "/v1/admin/users/" + created["user"]["id"] + "/password"
            status, _ = api(reset_path, "POST", {"value": "another-password"}, key=True)
            assert status in (400, 403, 405, 409)
            token = login(alice)
            assert api(mine + "/members", token=token)[0] == 200
            assert api(other + "/members", token=token)[0] == 403
            assert api(other + "/audit", token=token)[0] == 403
            assert api(mine + "/audit", token=token, admin=False)[0] == 404
            status, group = api(mine + "/groups/create", "POST", {"name": "Lab"}, token=token)
            assert status == 201
            assert api(mine + "/members/invite", "POST",
                       {"email": viewer + "@example.com", "subject": alice}, token=token)[0] == 409
            status, member = api(mine + "/members/invite", "POST",
                {"email": viewer + "@example.com", "subject": viewer}, token=token)
            assert status == 201, member
            member_token = login(viewer)
            assert api(mine + "/members", token=member_token)[0] == 403
            assert api("/v1/enrollments", "POST", {}, token=member_token, admin=False)[0] == 404
            # A registration link enrolls the computer; the enrollment codes
            # and the claim route of the self-service flow are gone.
            status, link = api(mine + "/join-links", "POST",
                                {"name": "Lab host", "max_uses": 1, "expires_in": 3600}, token=token)
            assert status == 201, link
            host = HostIdentity(bin_dir)
            status, claim = api("/v1/join/claim", "POST",
                {"token": link["token"], "host_key": base64.b64encode(host.public).decode(),
                 "name": "Lab host"}, admin=False)
            assert status == 201
            device_id = claim["device_id"]
            device_path = mine + "/devices/" + device_id
            group_path = mine + "/groups/" + group["id"] + "/members/" + member["id"]
            assert api(group_path, "PUT", {"state": "add"}, token=token)[0] == 200
            devices = "/v1/devices"
            ticket = devices + "/" + device_id + "/ticket"
            grant_path = f"/v2/devices/{device_id}/session-grants"
            grant_request = {"controller_key": base64.b64encode(host.public).decode()}
            assert api(grant_path, "POST", grant_request, admin=False)[0] == 401
            assert api(grant_path, "POST", grant_request, token=token)[0] == 404
            assert api(grant_path, "POST", grant_request, token=login(bob), admin=False)[0] == 403
            assert api(devices, token=member_token, admin=False)[1]["devices"] == []
            for permission in ("view", "control"):
                assert api(device_path + "/policy", "PUT", {"group": group["id"], "permission": permission},
                           token=token)[0] == 200
                assert api(devices, token=member_token, admin=False)[1]["devices"][0]["permission"] == permission
                assert api(ticket, "POST", {}, token=member_token, admin=False)[0] == 404
                status, result = api(grant_path, "POST", grant_request, token=member_token, admin=False)
                assert status == 201, result
                grant = base64.b64decode(result["grant"])
                assert len(grant) == 271 and grant[:5] == b"RFSG\x06"
                assert grant[69:85].hex() == mine.rsplit("/", 1)[1]
                assert grant[85:94] == device_id.encode()
                assert grant[94:126] == hashlib.sha256(host.public).digest()
                assert grant[142] == (1 if permission == "view" else 15)
                assert 0 < int.from_bytes(grant[151:159], "little") - int.from_bytes(grant[143:151], "little") <= 30
                assert grant[175:207] == host.public
            if len(sys.argv) > 2:
                managed_session(api, Path(temp), stack, bin_dir, relay, host, claim, mine, token, member_token,
                                device_path + "/policy", group["id"])
            assert api(group_path, "PUT", {"state": "remove"}, token=token)[0] == 200
            assert api(ticket, "POST", {}, token=member_token, admin=False)[0] == 404
            assert api(grant_path, "POST", grant_request, token=member_token, admin=False)[0] == 403
            assert api(device_path + "/revoke", "POST", {}, token=token)[0] == 200
            assert api(grant_path, "POST", grant_request, token=token, admin=False)[0] == 403
            status, audit = api(mine + "/audit", token=token)
            assert status == 200 and {"oidc_login", "group_create", "join_link_create", "join_link_claim"} <= {
                row["action"] for row in audit}
            for invalid in ({"nonce": "wrong"}, {"iss": "https://other.example.com"}, {"aud": "wrong"}):
                _, params, code = begin(alice, **invalid)
                status, _ = http_json(redirect + "?" + urlencode({"state": params["state"][0], "code": code}),
                                      accept_error=True)
                assert status == 401
            assert api("/admin/v1/session/start", "POST", {}, extra={"Origin": customer})[0] == 403
            # Exercise the address window and global pending-flow limit independently.
            def public_start(client):
                return api("/v1/signin/start", "POST", {}, admin=False,
                           extra={"X-Forwarded-For": f"192.0.2.{client}"})[0]

            for client, count in ((1, 120), (2, 120), (3, 16)):
                for _ in range(count):
                    assert public_start(client) == 200
                assert public_start(client) == 429
            assert public_start(4) == 429
            start, params, code = begin(alice, browser=True)
            approve(start, params, code)
            assert api("/v1/signin/poll", "POST", {"poll": start["poll"]}, admin=False)[0] == 401
            body = json.dumps({"poll": start["poll"]}).encode()
            headers = {"Content-Type": "application/json", "Origin": private}
            with urlopen(Request(private + "/admin/v1/session/poll", data=body, headers=headers), timeout=5) as response:
                cookie = response.headers["Set-Cookie"]
            assert "httponly" in cookie.lower() and "secure" in cookie.lower() and "samesite=strict" in cookie.lower()
            headers = {"Cookie": cookie.split(";")[0]}
            assert api(mine + "/audit", extra=headers)[0] == 200
            assert api(mine + "/groups/create", "POST", {"name": "No origin"}, extra=headers)[0] == 403
        except BaseException:
            print(log.read_text(), file=sys.stderr)
            raise
    print("Mock OIDC issuer, PKCE, JWT claim validation, replay, cookie CSRF, organization isolation and group ACL passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
