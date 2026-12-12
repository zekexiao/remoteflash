"""Exercise standalone TFR3 discovery and both data planes without a master."""

import hashlib
import hmac
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time
from contextlib import ExitStack, contextmanager

from relay_test_support import frame, read_exact, read_record, relay_ports, start_process, wait_port

MAGIC = b"TFR3"
KEY = b"standalone-test-key"
ID = b"123456789"
HOST_KEY = bytes(range(1, 33))
IP = socket.inet_aton("127.0.0.1")
REGISTER = MAGIC + b"\x01" + ID + HOST_KEY
LOOKUP = MAGIC + b"\x03" + ID
ACK = MAGIC + b"\x02"
REPLY = MAGIC + b"\x04"
OTHER_KEY = REGISTER[:14] + HOST_KEY[::-1]


def authenticated(base, key=KEY, skew=0):
    proof = base + struct.pack("<BQH", 1, int(time.time()) + skew, 16) + os.urandom(16)
    return proof + hmac.digest(hashlib.sha256(key).digest(), proof, "sha256")


def tcp(stack, port, timeout=2):
    return stack.enter_context(socket.create_connection(("127.0.0.1", port), timeout=timeout))


def udp(stack):
    sock = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
    sock.bind(("127.0.0.1", 0))
    sock.settimeout(2)
    return sock


def silent(sock):
    timeout = sock.gettimeout()
    try:
        sock.settimeout(0.15)
        assert not sock.recv(256), "unexpected relay response"
    except socket.timeout:
        pass
    finally:
        sock.settimeout(timeout)


@contextmanager
def server(args, port, log):
    with ExitStack() as stack:
        process = start_process(stack, args, log=log)
        wait_port(port, process)
        yield


def exercise(args, port, log, forget):
    target = ("127.0.0.1", port)
    endpoint = IP + struct.pack(">H", port)
    with server(args, port, log), ExitStack() as stack:
        host, client, other = (udp(stack) for _ in range(3))
        valid = authenticated(REGISTER)
        for invalid in (REGISTER, authenticated(REGISTER, b"wrong"), valid + b"\x00",
                        authenticated(REGISTER, skew=-302), authenticated(REGISTER, skew=302)):
            host.sendto(invalid, target)
            assert host.recv(256) == ACK + b"\x04"
        host.sendto(authenticated(REGISTER[:14] + bytes(32)), target)
        silent(host)
        host.sendto(valid, target)
        assert host.recv(256) == ACK + b"\0"
        other.sendto(valid, target)
        silent(other)
        other.sendto(authenticated(REGISTER), target)
        assert other.recv(256) == ACK + b"\x02"
        other.sendto(authenticated(OTHER_KEY), target)
        assert other.recv(256) == ACK + b"\x05"

        miss = tcp(stack, port)
        miss.sendall(frame(authenticated(LOOKUP)))
        assert read_record(miss) == REPLY + b"\x01", "must not mix UDP and TCP presence"
        client.sendto(LOOKUP, target)
        assert client.recv(256) == REPLY + b"\x04"
        lookup = authenticated(LOOKUP)
        client.sendto(lookup, target)
        reply = client.recv(256)
        assert len(reply) == 92 and reply[:6] == REPLY + b"\0" and reply[54:] == endpoint + HOST_KEY
        token = reply[6:54]
        assert host.recv(256) == MAGIC + b"\x09" + token + endpoint
        assert host.recv(256) == MAGIC + b"\x06" + IP + struct.pack(">H", client.getsockname()[1])
        assert client.recv(256) == MAGIC + b"\x06" + IP + struct.pack(">H", host.getsockname()[1])
        replay = tcp(stack, port)
        replay.sendall(frame(lookup))
        silent(replay)

        probe = MAGIC + b"\x0btest"
        nat_reply = MAGIC + b"\x0ctest" + IP + struct.pack(">H", client.getsockname()[1])
        client.sendto(probe, target)
        replies = [client.recvfrom(64) for _ in range(2)]
        nat = ("127.0.0.1", port + 2)
        assert sorted(replies) == [(nat_reply, target), (nat_reply, nat)]
        client.sendto(probe, nat)
        assert client.recvfrom(64) == (nat_reply, nat)
        silent(client)
        client.sendto(probe + b"\0", target)
        silent(client)

        bind = MAGIC + b"\x0a" + token
        host.sendto(bind, target)
        other.sendto(bind, target)
        client.sendto(bind[:21], target)
        client.sendto(bind[:-1] + bytes([bind[-1] ^ 1]), target)
        host.sendto(b"encrypted-udp", target)
        silent(other)
        silent(client)
        client.sendto(bind, target)
        client.sendto(b"encrypted-udp", target)
        assert host.recv(256) == b"encrypted-udp"

        wrong_plane = tcp(stack, port)
        wrong_plane.sendall(frame(bind))
        assert wrong_plane.recv(1) == b"", "UDP token must not bind on TCP"
        control = tcp(stack, port)
        control.sendall(frame(authenticated(REGISTER)))
        assert read_record(control) == ACK + b"\0"
        control.sendall(frame(authenticated(REGISTER[:5] + b"987654321" + HOST_KEY)))
        assert read_record(control) == ACK + b"\x02"
        with socket.create_connection(target, timeout=2) as collision:
            collision.sendall(frame(authenticated(REGISTER)))
            assert read_record(collision) == ACK + b"\x02"
        for number in (1, 2, 3):
            with socket.create_connection(target, timeout=2) as query:
                query.sendall(frame(authenticated(LOOKUP)))
                reply = read_record(query)
                assert reply[:6] == REPLY + b"\0" and reply[54:] == endpoint + HOST_KEY
                tcp_bind = MAGIC + b"\x0a" + reply[6:54]
                assert read_record(control) == MAGIC + b"\x09" + reply[6:54] + endpoint
            if number == 3:
                issued = time.monotonic()
                break
            first, second = tcp(stack, port), tcp(stack, port)
            first.sendall(frame(tcp_bind) + frame(b"buffered"))
            second.sendall(frame(tcp_bind) + frame(b"early-reply"))
            assert read_record(second) == b"buffered"
            assert read_record(first) == b"early-reply"
            # Split the header and body across writes, then coalesce mixed-size records.
            burst = (frame(b"x") + frame(bytes(1200)) + frame(b"tail")) * 128
            for part in (burst[:1], burst[1:99], burst[99:]):
                first.sendall(part)
            assert read_exact(second, len(burst)) == burst
            if number == 1:
                original = first, second
        original[1].sendall(frame(b"first-still-open"))
        assert read_record(original[0]) == b"first-still-open"
        second.sendall(struct.pack("<H", 1201))
        assert first.recv(1) == b"", "invalid record length must close the pair"
        host.sendto(b"udp-still-open", target)
        assert client.recv(256) == b"udp-still-open"
        last_host_packet = time.monotonic()
        other.sendto(bind, target)
        other.sendto(b"too-early", target)
        silent(client)
        assert tcp(stack, port, timeout=8).recv(1) == b"", "empty TCP connections must time out"
        # After NAT remapping only the silent side may be replaced.
        time.sleep(max(0, 16 - (time.monotonic() - last_host_packet)))
        client.sendto(bind, target)
        other.sendto(bind, target)
        other.sendto(b"remapped", target)
        assert client.recv(256) == b"remapped"
        host.sendto(b"stale", target)
        silent(client)
        client.sendto(b"reverse", target)
        assert other.recv(256) == b"reverse"
        time.sleep(max(0, 31 - (time.monotonic() - issued)))
        expired = tcp(stack, port)
        expired.sendall(frame(tcp_bind))
        assert expired.recv(1) == b"", "expired pending token must not bind"
        assert subprocess.run(forget, capture_output=True, timeout=5).returncode != 0, "state must be locked"

    with server(args + ["--relay-only"], port, log), ExitStack() as stack:
        host, client = udp(stack), udp(stack)
        host.sendto(authenticated(OTHER_KEY), target)
        assert host.recv(256) == ACK + b"\x05", "persistent identity must survive restart"
        client.sendto(authenticated(LOOKUP), target)
        assert client.recv(256) == REPLY + b"\x01", "presence must not survive restart"
        host.sendto(authenticated(REGISTER), target)
        assert host.recv(256) == ACK + b"\0"
        client.sendto(authenticated(LOOKUP), target)
        assert client.recv(256)[54:] == endpoint + HOST_KEY
        assert host.recv(256)[:5] == MAGIC + b"\x09"
        silent(host)
        silent(client)
    subprocess.run(forget, check=True, timeout=5)
    with server(args, port, log), ExitStack() as stack:
        host = udp(stack)
        host.sendto(authenticated(OTHER_KEY), target)
        assert host.recv(256) == ACK + b"\0"


def main():
    port, _ = relay_ports(with_forwarder=False)
    with tempfile.TemporaryDirectory(prefix="rf-standalone-") as directory:
        root = Path(directory)
        state = root / "bindings"
        secret = root / "access-key"
        log = root / "forwarder.log"
        secret.write_bytes(KEY + b"\r\n")
        args = [sys.argv[1], "--standalone", "--port", str(port), "--state-file", str(state),
                "--access-key-file", str(secret), "--advertise-ip", "127.0.0.1"]
        forget = [sys.argv[1], "--standalone", "--state-file", str(state), "--forget-id", ID.decode()]
        try:
            exercise(args, port, log, forget)
            state.write_bytes(b"corrupt")
            assert subprocess.run(args, capture_output=True, timeout=5).returncode != 0
            assert subprocess.run(args + ["--master", "127.0.0.1"], capture_output=True, timeout=5).returncode != 0
        except BaseException:
            if log.exists():
                print(log.read_text(), file=sys.stderr)
            raise
    print("standalone UDP/TCP relay, authentication, NAT probes and persistent bindings verified")


if __name__ == "__main__":
    main()
