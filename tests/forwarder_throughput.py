"""Measure verified TCP or UDP payload throughput of one or more forwarder builds on loopback."""

import argparse
import hashlib
import hmac
import os
import socket
import statistics
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack

from relay_test_support import connect, frame, loopback, read_exact, relay_ports_n, start_process, wait_port


def udp_rounds(stack, port, bind, size, mib, rounds):
    src, dst = (stack.enter_context(socket.socket(type=socket.SOCK_DGRAM)) for _ in range(2))
    for side in (src, dst):
        side.settimeout(2)
        side.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024 * 1024)
        side.connect(("127.0.0.1", port))
        side.send(bind)
    dst.send(b"ready")
    if src.recv(2048) != b"ready":
        raise RuntimeError("pairing failed")
    burst = [os.urandom(size) for _ in range(128)]

    def transfer(n):
        start = time.perf_counter()
        for _ in range(n):
            for packet in burst:
                src.send(packet)
            for packet in burst:
                if dst.recv(2048) != packet:
                    raise RuntimeError("lost, reordered or corrupt UDP datagram")
        return n * len(burst) * size / (time.perf_counter() - start) / 2**20

    transfer(4)
    return [transfer(max(1, mib * 1024 * 1024 // (size * len(burst)))) for _ in range(rounds)]


def measure(exe, size, mib, rounds, udp):
    secret = os.urandom(16).hex()
    token = os.urandom(16)
    bind = b"TFR3\x0a" + token + hmac.digest(hashlib.sha256(secret.encode()).digest(), token, "sha256")
    with ExitStack() as stack:
        master, port = relay_ports_n(2)
        server = start_process(stack, [exe, "--master", loopback(master), "--port", str(port),
                                       "--master-secret", secret])
        wait_port(port, server)
        if udp:
            return udp_rounds(stack, port, bind, size, mib, rounds)
        # Different payloads within each block check frame order as well as content.
        count = 65536 // (size + 2)
        block = b"".join(frame(os.urandom(size)) for _ in range(count))
        blocks = max(1, mib * 1024 * 1024 // (count * size))
        bind = frame(bind)
        src, dst = (stack.enter_context(connect(port)) for _ in range(2))
        src.sendall(bind)
        dst.sendall(bind + frame(b"ready"))
        if read_exact(src, 7) != frame(b"ready"):
            raise RuntimeError("pairing failed")
        pool = stack.enter_context(ThreadPoolExecutor(max_workers=1))

        def send(n):
            for _ in range(n):
                src.sendall(block)

        def transfer(n):
            start = time.perf_counter()
            sender = pool.submit(send, n)
            for _ in range(n):
                if read_exact(dst, len(block)) != block:
                    raise RuntimeError("forwarded bytes differ")
            sender.result()
            return n * count * size / (time.perf_counter() - start) / 2**20

        transfer(16)
        return [transfer(blocks) for _ in range(rounds)]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", nargs="+", help="forwarder executable(s), baseline first")
    parser.add_argument("--udp", action="store_true", help="use verified 128-datagram bursts")
    parser.add_argument("--mib", type=int, default=64, help="approximate payload per round")
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument("--sizes", type=int, nargs="+", default=[1200, 128])
    args = parser.parse_args()
    if min(args.rounds, args.mib, *args.sizes) < 1 or max(args.sizes) > 1200:
        parser.error("use positive values and record sizes up to 1200")
    for size in args.sizes:
        baseline = None
        for exe in args.exe:
            rates = measure(exe, size, args.mib, args.rounds, args.udp)
            median = statistics.median(rates)
            baseline = baseline or median
            print(f"{exe} {'UDP' if args.udp else 'TCP'} {size} bytes: {median:.1f} MiB/s ({median / baseline:.2f}x), "
                  f"rounds {[round(r, 1) for r in rates]}", flush=True)
