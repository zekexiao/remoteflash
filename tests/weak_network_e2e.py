#!/usr/bin/env python3
"""Weak-network acceptance run for direct (IP-mode) sessions.

Starts a real ``remoteflash_host`` on loopback, inserts ``tools/weak_net_proxy.py``
between it and ``remoteflash_session_probe``, and runs the probe through a set
of loss/delay profiles. Each run reports the client's own view (activation,
reassembled frames, loss events, NACKs, quality score) next to the proxy's
measured drop rate, so a regression in FEC/NACK/reassembly shows up as a gap
between the two.

Needs a desktop (the host captures the screen) and the ``win-release`` build:

    python tests/weak_network_e2e.py
    python tests/weak_network_e2e.py --scenarios 0/0/0/0,10/10/20/5,25/25/60/10

Scenario syntax: ``loss_c2h/loss_h2c/delay_ms/jitter_ms`` (percent, percent, ms, ms).
Not part of CTest for the same reason as remoteflash_session_probe.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
from contextlib import ExitStack
from dataclasses import dataclass, field

from relay_test_support import (
    DEFAULT_BIN, EXE, ROOT, STEADY_RE, capture_paths, loopback, read_lines,
    run_probe, start_capture_host, start_process, wait_for_line,
)

ACTIVATION_RE = re.compile(
    r"activation=(?P<activated>\d+) ms=(?P<ms>[\d.]+) path=(?P<path>[\w-]+) quality=(?P<quality>\d+) "
    r"rttMs=(?P<rtt>[-\d.]+) loss=(?P<loss>\d+) jitterMs=(?P<jitter>[\d.]+)"
)


@dataclass
class Scenario:
    loss_c2h: float
    loss_h2c: float
    delay_ms: float = 0.0
    jitter_ms: float = 0.0

    def label(self) -> str:
        return f"{self.loss_c2h:g}/{self.loss_h2c:g}% {self.delay_ms:g}ms+/-{self.jitter_ms:g}"


@dataclass
class Result:
    scenario: Scenario
    activated: bool = False
    pass_: bool = False
    frames: int = 0
    lost_packets: int = 0
    loss_events: int = 0
    nacks: int = 0
    quality: int = 0
    rtt_ms: float = 0.0
    proxy_sent: int = 0
    proxy_dropped: int = 0
    output: str = ""
    stats: dict = field(default_factory=dict)


def parse_scenarios(text: str) -> list[Scenario]:
    scenarios = []
    for part in text.split(","):
        part = part.strip()
        if not part:
            continue
        fields = part.split("/")
        if len(fields) != 4:
            raise SystemExit(f"bad scenario {part!r}; expected loss_c2h/loss_h2c/delay_ms/jitter_ms")
        scenarios.append(Scenario(*(float(f) for f in fields)))
    if not scenarios:
        raise SystemExit("no scenarios")
    return scenarios


def parse_stats(lines: list[str]) -> dict:
    for line in reversed(lines):
        if line.startswith("[stats] "):
            try:
                return json.loads(line[len("[stats] "):])
            except json.JSONDecodeError:
                continue
    return {}


def run_scenario(
    scenario: Scenario,
    probe_exe: str,
    host_port: int,
    proxy_port: int,
    password: str,
    watch_ms: int,
    probe_data: str,
    proxy_log: str,
) -> Result:
    result = Result(scenario=scenario)
    args = [
        sys.executable,
        os.path.join(ROOT, "tools", "weak_net_proxy.py"),
        "--listen", loopback(proxy_port),
        "--target", loopback(host_port),
        "--loss-c2h", str(scenario.loss_c2h),
        "--loss-h2c", str(scenario.loss_h2c),
        "--delay-ms", str(scenario.delay_ms),
        "--jitter-ms", str(scenario.jitter_ms),
        "--stats-interval", "1",
    ]
    args += ["--seed", "42"]
    print(f"\n=== {scenario.label()} ===", flush=True)
    with ExitStack() as stack:
        start_process(stack, args, log=proxy_log)
        if not wait_for_line(proxy_log, "listening", time.monotonic() + 5):
            raise SystemExit("proxy did not start:\n" + "\n".join(read_lines(proxy_log)))
        result.output = run_probe(probe_exe, proxy_port, password, watch_ms, probe_data, 30)
        print(result.output.strip(), flush=True)
        result.pass_ = "PROBE PASS" in result.output
    result.stats = parse_stats(read_lines(proxy_log))

    act = ACTIVATION_RE.search(result.output)
    steady = STEADY_RE.search(result.output)
    if act:
        result.activated = act.group("activated") == "1"
        result.rtt_ms = float(act.group("rtt"))
    if steady:
        result.frames = int(steady.group("frames"))
        result.loss_events = int(steady.group("loss_events"))
        result.lost_packets = int(steady.group("lost_packets"))
        result.nacks = int(steady.group("nacks"))
        result.quality = int(steady.group("quality"))
        result.rtt_ms = float(steady.group("rtt"))
    h2c = result.stats.get("h2c", {})
    result.proxy_sent = int(h2c.get("packets", 0))
    result.proxy_dropped = int(h2c.get("dropped", 0))
    return result


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--bin", default=DEFAULT_BIN, help="directory with the built executables")
    parser.add_argument("--host-port", type=int, default=47850, help="host UDP port (default 47850)")
    parser.add_argument("--proxy-port", type=int, default=47900, help="client-facing proxy port (default 47900)")
    parser.add_argument("--password", default="abc123", help="host access password (6 chars)")
    parser.add_argument("--watch-ms", type=int, default=5000, help="steady-state measurement window")
    parser.add_argument("--scenarios", default="0/0/0/0,5/5/0/0,10/10/20/5,20/20/40/10",
                        help="comma-separated loss_c2h/loss_h2c/delay_ms/jitter_ms")
    parser.add_argument("--fps", type=int, default=30, help="host capture fps")
    parser.add_argument("--bitrate", type=int, default=8, help="host bitrate cap in Mbps")
    parser.add_argument("--codec", default="h264", choices=["h264", "hevc", "av1", "vp9"])
    parser.add_argument("--no-host", action="store_true", help="use an already running host on --host-port")
    parser.add_argument("--keep-state", action="store_true", help="reuse the temp identity/pin directories")
    args = parser.parse_args(argv)

    scenarios = parse_scenarios(args.scenarios)
    host_exe = os.path.join(args.bin, "remoteflash_host" + EXE)
    probe_exe = os.path.join(args.bin, "remoteflash_session_probe" + EXE)
    for exe in (host_exe, probe_exe):
        if not os.path.exists(exe):
            raise SystemExit(f"missing {exe}; build the win-release preset first")

    work, host_data, probe_data = capture_paths("rf-weaknet", args.keep_state)
    proxy_log = os.path.join(work, "proxy.log")

    with ExitStack() as stack:
        if not args.no_host:
            start_capture_host(stack, args, host_exe, host_data, os.path.join(work, "host.log"))
            print(f"host listening on 127.0.0.1:{args.host_port} ({args.fps} fps, {args.bitrate} Mbps, {args.codec})")
        results = [run_scenario(scenario, probe_exe, args.host_port, args.proxy_port,
                                args.password, args.watch_ms, probe_data, proxy_log) for scenario in scenarios]

    print("\nscenario           act  frames  lostPkts  lossEv  nacks  quality  rttMs  proxyDrop  probe")
    print("-----------------  ---  ------  --------  ------  -----  -------  -----  ---------  -----")
    ok = True
    for r in results:
        measured = (r.proxy_dropped / r.proxy_sent * 100) if r.proxy_sent else 0.0
        verdict = "PASS" if r.pass_ else "FAIL"
        print(f"{r.scenario.label():<17}  {int(r.activated):>3}  {r.frames:>6}  {r.lost_packets:>8}  "
              f"{r.loss_events:>6}  {r.nacks:>5}  {r.quality:>7}  {r.rtt_ms:>5.1f}  "
              f"{measured:>8.1f}%  {verdict}")
        # 100% loss is expected to fail; anything below must still activate and
        # deliver frames to be a meaningful "weak network" pass.
        if r.scenario.loss_c2h < 100 and r.scenario.loss_h2c < 100:
            ok = ok and r.pass_ and r.frames > 0
    print("\n" + ("WEAK-NET PASS" if ok else "WEAK-NET FAIL"))
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
