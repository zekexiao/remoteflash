"""Verify enterprise listener separation and mandatory network admission."""

import base64
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
from queue import Queue
import re
import shutil
import socket
import ssl
import struct
import subprocess
import sys
from threading import Thread
import urllib.error
import urllib.request
from urllib.parse import urlencode

from relay_standalone_e2e import ACK, LOOKUP, REGISTER, REPLY, authenticated
from relay_test_support import EXE, frame, http_json, loopback, master_environment, read_record, relay_fixture, relay_ports, start_process, wait_port


def sms_fixture(stack, temp, env):
    # Linux .NET uses the child process's OpenSSL trust store. Never install
    # test roots on the machine or turn off certificate verification.
    if not sys.platform.startswith("linux") or not shutil.which("openssl"):
        return None
    cert, key = Path(temp) / "gateway.pem", Path(temp) / "gateway.key"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=127.0.0.1", "-addext", "subjectAltName=IP:127.0.0.1",
                    "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True, timeout=15)
    received = Queue()

    class Gateway(BaseHTTPRequestHandler):
        def do_POST(self):
            if self.path != "/send" or self.headers.get("Authorization") != "Bearer fixture-token":
                self.send_error(403)
                return
            if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
                body = bytearray()
                while size := int(self.rfile.readline().strip(), 16):
                    body.extend(self.rfile.read(size))
                    self.rfile.read(2)
                self.rfile.readline()
            else:
                body = self.rfile.read(int(self.headers["Content-Length"]))
            received.put(json.loads(body))
            self.send_response(204)
            self.end_headers()

    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)
    server = ThreadingHTTPServer(("127.0.0.1", 0), Gateway)
    stack.callback(server.server_close)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    Thread(target=server.serve_forever, daemon=True).start()
    stack.callback(server.shutdown)
    env.update(SSL_CERT_FILE=str(cert), NO_PROXY="127.0.0.1", no_proxy="127.0.0.1")
    return "https://" + loopback(server.server_port) + "/send", received


def main():
    with relay_fixture("enterprise-admission") as (bin_dir, temp, stack):
        env = master_environment(temp)
        sms = sms_fixture(stack, temp, env)
        relay, public, admin = relay_ports()
        exe = Path(bin_dir) / "master" / ("remoteflash_master" + EXE)
        log = Path(temp) / "master.log"
        args = [str(exe), "--deployment-id", "enterprise-admission-test",
                "--port", str(relay), "--public-addr", loopback(public), "--admin-addr", loopback(admin),
                "--public-origin", "http://" + loopback(public),
                "--account-dir", str(Path(temp) / "account"), "--forwarder-secret", "test-worker",
                "--admin-key", "test-admin"]
        partial = subprocess.run(args, env={**env, "REMOTEFLASH_OIDC_CLIENT": "missing-issuer"},
                                 capture_output=True, text=True, timeout=8)
        assert partial.returncode == 2 and "OIDC requires" in partial.stderr, partial.stderr
        for extra, reason in ((["--access-key", "disallowed"], "unknown flag --access-key"),
                              (["--state-file", "legacy.state"], "unknown flag --state-file"),
                              (["--public-addr", loopback(admin)], "must both be host:port and use different ports")):
            rejected = subprocess.run(args + extra, env=env, capture_output=True, text=True, timeout=8)
            assert rejected.returncode == 2 and reason in rejected.stderr, rejected.stderr
        rejected = subprocess.run(args, env={**env, "REMOTEFLASH_POSTGRES": "", "REMOTEFLASH_SQLITE": ""},
                                  capture_output=True, text=True, timeout=8)
        assert rejected.returncode == 2 and "requires --account-dir, REMOTEFLASH_POSTGRES" in rejected.stderr
        master = start_process(stack, args, log=log, env=env)
        try:
            for port in (relay, public, admin):
                wait_port(port, master)
            customer = "http://" + loopback(public)
            private = "http://" + loopback(admin)
            status, meta = http_json(customer + "/v1/meta")
            assert status == 200 and meta["mode"] == "enterprise" and meta["account_required"]
            assert meta["deployment_id"] == "enterprise-admission-test" and len(meta["issuer_key"]) == 64
            assert "open" not in meta and "access_key" not in meta
            status, start = http_json(customer + "/v1/signin/start", "POST", {})
            assert status == 200 and start["url"].startswith("/v1/signin?state=")
            assert len(start["poll"]) == 43 and len(start["confirmation"]) == 12
            assert http_json(customer + "/v1/signin", accept_error=True)[0] == 401
            for path in ("/", "/api/status", "/api/audit", "/v1/admin/stats", "/api/auth-settings"):
                assert http_json(customer + path, accept_error=True)[0] == 404
            assert http_json(customer + "/v1/signup", "POST", {}, accept_error=True)[0] == 404
            for path in ("/v1/login", "/v1/oidc/start", "/v1/oidc/poll", "/v1/enrollments", "/v1/claim"):
                assert http_json(customer + path, "POST", {}, accept_error=True)[0] == 404
            assert http_json(customer + "/v1/devices", accept_error=True)[0] == 401
            assert http_json(private + "/v1/devices", accept_error=True)[0] == 404
            assert http_json(private + "/api/audit", accept_error=True)[0] == 401
            admin_headers = {"X-Admin-Key": "test-admin"}
            settings_url = private + "/api/auth-settings"
            assert http_json(settings_url, accept_error=True)[0] == 401
            status, settings = http_json(settings_url, headers=admin_headers)
            assert status == 200 and settings["mode"] == "local" and settings["registration"] == "closed"
            assert settings["emailPassword"] and not settings["oidcConfigured"]
            assert not settings["emailCode"] and not settings["smsCode"]
            plain = urllib.request.Request(settings_url, data=json.dumps(settings).encode(),
                                           headers={**admin_headers, "Content-Type": "text/plain"})
            try:
                urllib.request.urlopen(plain, timeout=5).close()
                raise AssertionError("Authentication settings accepted a text/plain write")
            except urllib.error.HTTPError as error:
                with error:
                    assert error.code in (400, 415)
            for invalid in ({"mode": "mixed"}, {"mode": "oidc"}, {"smsCode": True}, {"emailCode": True}):
                status, _ = http_json(settings_url, "POST", {**settings, **invalid}, admin_headers, accept_error=True)
                assert 400 <= status < 500
            assert http_json(settings_url, headers=admin_headers)[1] == settings
            assert http_json(private + "/api/audit", headers=admin_headers)[0] == 200
            status, console = http_json(private + "/api/status", headers=admin_headers)
            assert status == 200 and console["createUsers"] is True
            status, created = http_json(private + "/v1/admin/users", "POST",
                                        {"email": "first@example.com", "password": "correct-password", "role": "member"},
                                        admin_headers)
            assert status == 201, created
            assert created["user"]["email"] == "first@example.com" and created["role"] == "admin" and len(created["org"]) == 32
            assert http_json(private + "/v1/admin/users", "POST",
                             {"email": "first@example.com", "password": "correct-password"}, admin_headers,
                             accept_error=True)[0] == 409

            def form(path, fields):
                data = urlencode(fields).encode()
                request = urllib.request.Request(customer + path, data=data,
                                                 headers={"Content-Type": "application/x-www-form-urlencoded"})
                try:
                    with urllib.request.urlopen(request, timeout=5) as response:
                        return response.status, response.headers.get_content_type(), response.read().decode()
                except urllib.error.HTTPError as error:
                    with error:
                        return error.code, error.headers.get_content_type(), error.read().decode()

            status, start = http_json(customer + "/v1/signin/start", "POST", {})
            assert status == 200
            state = start["url"].split("state=", 1)[1]
            with urllib.request.urlopen(customer + start["url"], timeout=5) as response:
                page = response.read().decode()
                assert response.status == 200 and response.headers.get_content_type() == "text/html"
            assert f'name="state" value="{state}"' in page
            body = json.dumps({"poll": start["poll"]}).encode()
            pending = urllib.request.Request(customer + "/v1/signin/poll", data=body,
                                             headers={"Content-Type": "application/json"})
            with urllib.request.urlopen(pending, timeout=5) as response:
                assert response.status == 204
            fields = {"state": state, "email": "first@example.com", "confirmation": start["confirmation"]}
            status, kind, page = form("/v1/signin", {**fields, "password": "wrong-password"})
            assert status == 200 and kind == "text/html" and 'name="password"' in page
            status, kind, page = form("/v1/signin", {**fields, "password": "correct-password"})
            assert status == 200 and "Sign-in verified" in page
            status, session = http_json(customer + "/v1/signin/poll", "POST", {"poll": start["poll"]})
            assert status == 200 and session["user"]["email"] == "first@example.com"
            status, me = http_json(customer + "/v1/me", headers={"Authorization": "Bearer " + session["token"]})
            assert status == 200 and me["user"]["email"] == "first@example.com"

            # One registration link carries the whole server configuration and
            # enrolls the computer, so a client never types a relay address.
            user_headers = {"Authorization": "Bearer " + session["token"]}
            org = created["org"]
            assert http_json(customer + f"/admin/v1/orgs/{org}/join-links", accept_error=True)[0] == 404
            status, link = http_json(private + f"/admin/v1/orgs/{org}/join-links", "POST",
                                     {"name": "lab", "max_uses": 1, "expires_in": 3600, "allow_control": False},
                                     user_headers)
            assert status == 201, link
            assert link["url"] == customer + "/join#" + link["token"] and len(link["token"]) == 43
            assert http_json(customer + "/v1/join", "POST", {"token": "x" * 43}, accept_error=True)[0] == 404
            status, info = http_json(customer + "/v1/join", "POST", {"token": link["token"]})
            assert status == 200 and info["deployment_id"] == "enterprise-admission-test"
            assert len(info["issuer_key"]) == 64 and info["relay"] == f"127.0.0.1:{relay}"
            assert info["account_origin"] == customer and info["organization"]

            host_key = base64.b64encode(bytes(range(32))).decode()
            status, claim = http_json(customer + "/v1/join/claim", "POST",
                                      {"token": link["token"], "host_key": host_key, "name": "pc-1"})
            assert status == 201, claim
            assert len(claim["device_id"]) == 9 and claim["cert"] and not claim["allow_control"]
            assert http_json(customer + "/v1/join/claim", "POST",
                             {"token": link["token"], "host_key": host_key, "name": "pc-2"},
                             accept_error=True)[0] == 404

            policy_body = {"device_id": claim["device_id"], "refresh_token": claim["refresh_token"],
                           "host_key": host_key}
            status, policy = http_json(customer + "/v1/device/policy", "POST", policy_body)
            assert status == 200 and not policy["allow_control"]
            assert http_json(customer + "/v1/device/policy", "POST",
                             {**policy_body, "refresh_token": "wrong"}, accept_error=True)[0] == 401
            status, _ = http_json(private + f"/admin/v1/orgs/{org}/devices/{claim['device_id']}/control", "PUT",
                                  {"allow_control": True}, user_headers)
            assert status == 200
            status, policy = http_json(customer + "/v1/device/policy", "POST", policy_body)
            assert status == 200 and policy["allow_control"]
            status, devices = http_json(customer + "/v1/devices", headers=user_headers)
            assert status == 200 and any(d["device_id"] == claim["device_id"] for d in devices["devices"])
            status, _ = http_json(private + f"/admin/v1/orgs/{org}/join-links/{link['id']}/revoke", "POST", {},
                                  user_headers)
            assert status == 200 and http_json(customer + "/v1/join", "POST", {"token": link["token"]},
                                                accept_error=True)[0] == 404
            # Existing accounts can gain new login identifiers without creating
            # another member or losing their organization and device access.
            aliases = {"userId": created["user"]["id"], "username": "First.User", "phone": "+14155550123"}
            assert http_json(customer + "/api/auth-aliases", "POST", aliases, admin_headers, accept_error=True)[0] == 404
            assert http_json(private + "/api/auth-aliases", "POST", aliases, admin_headers)[0] == 200
            assert http_json(customer + "/v1/me", headers=user_headers, accept_error=True)[0] == 401
            methods = {**settings, "usernamePassword": True, "phonePassword": True, "emailPassword": False}
            assert http_json(settings_url, "POST", methods, admin_headers)[0] == 200
            for identifier in ("first.user", aliases["phone"]):
                _, start = http_json(customer + "/v1/signin/start", "POST", {})
                fields = {"state": start["url"].split("state=", 1)[1], "confirmation": start["confirmation"],
                          "action": "password", "password": "correct-password"}
                assert "Sign-in verified" not in form("/v1/signin", {**fields, "email": "first@example.com"})[2]
                assert "Sign-in verified" in form("/v1/signin", {**fields, "email": identifier})[2]
                _, login = http_json(customer + "/v1/signin/poll", "POST", {"poll": start["poll"]})
                assert login["user"]["id"] == aliases["userId"]
            if sms:
                url, received = sms
                delivery = {**settings["delivery"], "smsUrl": url, "smsToken": "fixture-token"}
                status, saved = http_json(settings_url, "POST", {**methods, "smsCode": True, "delivery": delivery}, admin_headers)
                assert status == 200 and saved["delivery"]["smsReady"] and not saved["delivery"]["smsToken"]
                _, start = http_json(customer + "/v1/signin/start", "POST", {})
                fields = {"state": start["url"].split("state=", 1)[1], "action": "login", "email": aliases["phone"]}
                status, _, page = form("/v1/signin", {**fields, "send": "yes"})
                assert status == 200
                # Enter activates the first submit button of the code form.
                code_form = next(block for block in re.findall(r"<form\b.*?</form>", page, re.S)
                                 if 'name="code"' in block and 'value="login"' in block)
                assert 'name="send"' not in re.search(r"<button\b[^>]*>", code_form)[0]
                message = received.get(timeout=5)
                assert message["phone"] == aliases["phone"] and len(message["code"]) == 6
                fields.update(code=message["code"], confirmation=start["confirmation"])
                wrong = "0" * 12 if start["confirmation"] != "0" * 12 else "1" * 12
                assert "Sign-in verified" not in form("/v1/signin", {**fields, "confirmation": wrong})[2]
                poll = {"poll": start["poll"]}
                unapproved = urllib.request.Request(customer + "/v1/signin/poll", data=json.dumps(poll).encode(),
                                                    headers={"Content-Type": "application/json"})
                with urllib.request.urlopen(unapproved, timeout=5) as response:
                    assert response.status == 204
                assert "Sign-in verified" in form("/v1/signin", fields)[2]
                assert form("/v1/signin", fields)[0] == 401
                _, login = http_json(customer + "/v1/signin/poll", "POST", poll)
                assert login["user"]["id"] == aliases["userId"]
                assert http_json(customer + "/v1/signin/poll", "POST", poll, accept_error=True)[0] == 401
            assert http_json(settings_url, "POST", settings, admin_headers)[0] == 200
            # Both listeners answer a primary probe. The second only handles probes.
            with socket.socket(type=socket.SOCK_DGRAM) as sock:
                sock.settimeout(3)
                sock.bind(("127.0.0.1", 0))
                primary, secondary = ("127.0.0.1", relay), ("127.0.0.1", relay + 2)
                src = socket.inet_aton("127.0.0.1") + struct.pack(">H", sock.getsockname()[1])
                probe = b"TFR3\x0btest"
                reply = b"TFR3\x0ctest" + src
                sock.sendto(probe, primary)
                assert {sock.recvfrom(64), sock.recvfrom(64)} == {(reply, primary), (reply, secondary)}
                sock.sendto(REGISTER, secondary)
                sock.sendto(probe, secondary)
                assert sock.recvfrom(64) == (reply, secondary)
            for request, reject in ((REGISTER, ACK), (LOOKUP, REPLY)):
                for message in (request, authenticated(request)):
                    with socket.socket(type=socket.SOCK_DGRAM) as udp, \
                         socket.create_connection(("127.0.0.1", relay), timeout=3) as tcp:
                        udp.settimeout(3)
                        udp.sendto(message, ("127.0.0.1", relay))
                        assert udp.recv(256) == reject + b"\x04"
                        tcp.sendall(frame(message))
                        assert read_record(tcp) == reject + b"\x04"
        except BaseException:
            print(log.read_text(), file=sys.stderr)
            raise
    print("Enterprise rejects open and access-key TCP/UDP admission; public and admin routes are disjoint")
    return 0


if __name__ == "__main__":
    sys.exit(main())
