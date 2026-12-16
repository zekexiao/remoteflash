"""Process-level PostgreSQL standby takeover and old-leader fencing check.

Starts two real master processes on one isolated PostgreSQL schema. The leader
persists an account override; a --standby replica waits on the deployment lock.
Terminating only the leader's PostgreSQL lock backend lets the standby take
over. The old leader's next write (and health probe) must be rejected with 503
while the new leader serves the persisted account and accepts writes.

Requires REMOTEFLASH_TEST_POSTGRES and psql (REMOTEFLASH_TEST_PSQL may name it).
"""

import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import time

from relay_test_support import (
    EXE, EnterpriseAccount, http_json, loopback, read_lines, relay_fixture,
    relay_ports_n, wait_for_line,
)


def parse_conn(text):
    values = {}
    for part in text.split(";"):
        if "=" in part:
            key, value = part.split("=", 1)
            values[key.strip().lower()] = value.strip()
    return values


def conn_text(values):
    return ";".join(f"{key}={value}" if key != "application name" else f"Application Name={value}"
                    for key, value in values.items())


def psql_run(psql, conn, sql, capture=True):
    env = os.environ.copy()
    if password := conn.get("password"):
        env["PGPASSWORD"] = password
    command = [psql, "-h", conn.get("host", "127.0.0.1"), "-p", conn.get("port", "5432"),
               "-U", conn.get("username", "postgres"), "-d", conn.get("database", "postgres"),
               "-v", "ON_ERROR_STOP=1", "-tAc", sql]
    return subprocess.run(command, env=env, capture_output=capture, text=True, timeout=20)


def connect_port(port, process=None, timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process is not None and process.poll() is not None:
            raise AssertionError(f"master exited with {process.returncode}")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.3):
                return
        except OSError:
            time.sleep(0.1)
    raise AssertionError(f"port {port} did not open")


def main():
    pg = os.environ.get("REMOTEFLASH_TEST_POSTGRES", "")
    if not pg.strip():
        print("SKIP: REMOTEFLASH_TEST_POSTGRES is not configured")
        return 77
    psql = os.environ.get("REMOTEFLASH_TEST_PSQL") or shutil.which("psql")
    if not psql:
        print("SKIP: psql is not available (set REMOTEFLASH_TEST_PSQL)")
        return 77

    with relay_fixture("postgres-standby") as (bin_dir, temp, stack):
        schema = "rf_pg_standby_" + secrets.token_hex(6)
        base = parse_conn(pg)
        try:
            if psql_run(psql, base, f"DROP SCHEMA IF EXISTS {schema} CASCADE; CREATE SCHEMA {schema}").returncode != 0:
                raise AssertionError("could not create isolated PostgreSQL schema")
        except Exception as error:
            print(f"SKIP: cannot reach PostgreSQL with psql: {error}")
            return 77

        first = relay_ports_n(3)
        second = relay_ports_n(3)
        while set(first) & set(second):
            second = relay_ports_n(3)
        app_leader = "rf-leader-" + secrets.token_hex(4)
        app_standby = "rf-standby-" + secrets.token_hex(4)
        account_dir = Path(temp) / "account"
        logs = []
        processes = []

        def start(ports, app_name, extra):
            conn = dict(base)
            conn["search path"] = schema
            conn["application name"] = app_name
            env = os.environ.copy()
            env["REMOTEFLASH_POSTGRES"] = conn_text(conn)
            env.pop("REMOTEFLASH_SQLITE", None)
            relay, public, admin = ports
            log = Path(temp) / f"{app_name}.log"
            logs.append(log)
            args = [
                str(Path(bin_dir) / "master" / ("remoteflash_master" + EXE)),
                "--deployment-id", "postgres-standby-test",
                "--port", str(relay), "--public-addr", loopback(public), "--admin-addr", loopback(admin),
                "--public-origin", "http://" + loopback(public),
                "--account-dir", str(account_dir), "--forwarder-secret", "test-worker",
                "--admin-key", "test-admin",
            ] + extra
            stream = open(log, "w", encoding="utf-8")
            process = subprocess.Popen(args, stdin=subprocess.DEVNULL, stdout=stream, stderr=subprocess.STDOUT,
                                       env=env)
            process._rf_log = (log, stream)
            processes.append(process)
            return process, log

        try:
            leader, leader_log = start(first, app_leader, [])
            for port in first:
                connect_port(port, leader)
            api = "http://" + loopback(first[1])
            console = "http://" + loopback(first[2])
            account = EnterpriseAccount(api, console, "test-admin", f"standby-{secrets.token_hex(5)}@example.com")
            created = account.create_user()
            token = account.sign_in()
            user_headers = {"Authorization": "Bearer " + token}
            admin_headers = {"X-Admin-Key": "test-admin"}
            status, _ = http_json(console + "/v1/admin/plans", "POST", {
                "action": "override", "scope": "user", "targetId": account.user_id,
                "limits": {"maxFileBytes": 321},
            }, admin_headers)
            assert status == 200, status

            standby, standby_log = start(second, app_standby, ["--standby"])
            assert wait_for_line(standby_log, "standby waiting for the PostgreSQL deployment lock",
                                 time.monotonic() + 15), "standby did not report waiting"
            assert standby.poll() is None, "standby exited while waiting"
            # The waiting replica has not bound its listeners yet.
            assert http_json(api + "/v1/meta", accept_error=True)[0] == 200

            result = psql_run(psql, base,
                              "SELECT pg_terminate_backend(pid) FROM pg_stat_activity "
                              "WHERE datname=current_database() AND application_name=" +
                              "'" + app_leader + "'")
            assert result.returncode == 0, result.stderr
            for port in second:
                connect_port(port, standby, timeout=20)

            standby_api = "http://" + loopback(second[1])
            standby_console = "http://" + loopback(second[2])
            status, meta = http_json(standby_api + "/v1/meta")
            assert status == 200 and meta["deployment_id"] == "postgres-standby-test"
            status, me = http_json(standby_api + "/v1/me", headers=user_headers)
            assert status == 200 and me["user"]["id"] == created["user"]["id"], (status, me)

            # The old leader still listens, but its Store lost the lease row.
            write = {"action": "override", "scope": "user", "targetId": account.user_id,
                     "limits": {"maxFileBytes": 555}}
            status, body = http_json(console + "/v1/admin/plans", "POST", write, admin_headers, accept_error=True)
            assert status == 503 and body.get("error") == "not_leader", (status, body)
            status, health = http_json(console + "/healthz", accept_error=True)
            assert status == 503, (status, health)
            status, _ = http_json(standby_console + "/v1/admin/plans", "POST", write, admin_headers)
            assert status == 200, status
            status, plans = http_json(standby_console + "/v1/admin/plans", headers=admin_headers)
            assert status == 200
            assert any(row.get("limits", {}).get("maxFileBytes") == 555
                       for row in plans.get("overrides", [])), plans
        except BaseException:
            for log in logs:
                if log.exists():
                    print(f"--- {log.name} ---", file=sys.stderr)
                    print(log.read_text(encoding="utf-8", errors="replace")[-3000:], file=sys.stderr)
            raise
        finally:
            for process in processes:
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        process.kill()
                _, stream = process._rf_log
                stream.close()
            try:
                psql_run(psql, base, f"DROP SCHEMA IF EXISTS {schema} CASCADE", capture=True)
            except Exception:
                pass
    print("POSTGRES STANDBY E2E PASS (real master takeover, persisted state, old-leader 503 fence)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
