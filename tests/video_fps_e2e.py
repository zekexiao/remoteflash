#!/usr/bin/env python3
"""Video-playback throughput check for the Windows host.

Starts ``remoteflash_video_sim`` as a full-screen video-like source that
presents a new detailed frame every refresh, runs ``remoteflash_host`` on
loopback, and connects ``remoteflash_session_probe`` to count the frames that
actually arrive. The probe's own count over the measurement window is the
frame rate being checked; the host's and the simulator's logs are printed next
to it so a shortfall can be attributed.

    python tests/video_fps_e2e.py
    python tests/video_fps_e2e.py --fps 120 --bitrate 30 --min-fps 100

Needs a desktop (the simulator takes over the screen) and the ``win-release``
build. Not part of CTest for the same reason as ``remoteflash_session_probe``.
"""

from __future__ import annotations

import argparse
import os
import re
import sys
import time
from contextlib import ExitStack

from relay_test_support import (
    DEFAULT_BIN, EXE, STEADY_RE, capture_paths, read_lines, run_probe, start_capture_host, start_process,
)

HOST_FPS_RE = re.compile(r"^fps (?P<fps>[\d.]+)\s")
SIM_RE = re.compile(r"^VIDEO_SIM frames=(?P<frames>\d+) active=(?P<seconds>[\d.]+)s fps=(?P<fps>[\d.]+)")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--bin", default=DEFAULT_BIN, help="directory with the built executables")
    parser.add_argument("--host-port", type=int, default=47860, help="host UDP port (default 47860)")
    parser.add_argument("--password", default="abc123", help="host access password (6 chars)")
    parser.add_argument("--fps", type=int, default=144, help="host capture frame rate cap")
    parser.add_argument("--bitrate", type=int, default=40, help="host bitrate cap in Mbps")
    parser.add_argument("--codec", default="h264", choices=["h264", "hevc", "av1", "vp9"])
    parser.add_argument("--watch-ms", type=int, default=15000, help="steady-state measurement window")
    parser.add_argument("--min-fps", type=float, default=100.0, help="frame rate the probe must reach")
    args = parser.parse_args(argv)

    host_exe = os.path.join(args.bin, "remoteflash_host" + EXE)
    probe_exe = os.path.join(args.bin, "remoteflash_session_probe" + EXE)
    sim_exe = os.path.join(args.bin, "remoteflash_video_sim" + EXE)
    for exe in (host_exe, probe_exe, sim_exe):
        if not os.path.exists(exe):
            raise SystemExit(f"missing {exe}; build the win-release preset first")

    work, host_data, probe_data = capture_paths("rf-fps-e2e")
    host_log = os.path.join(work, "host.log")
    sim_log = os.path.join(work, "sim.log")

    # The simulator has to outlast activation plus the measurement window.
    sim_seconds = args.watch_ms // 1000 + 20
    with ExitStack() as stack:
        start_process(stack, [sim_exe, "--seconds", str(sim_seconds)], log=sim_log,
                      stop_timeout=sim_seconds + 10, terminate=False)
        time.sleep(3.0)
        start_capture_host(stack, args, host_exe, host_data, host_log)
        probe_out = run_probe(probe_exe, args.host_port, args.password, args.watch_ms, probe_data, 40)
        print(probe_out.strip(), flush=True)

    steady = STEADY_RE.search(probe_out)
    if not steady:
        print("no steady-state line from the probe", file=sys.stderr)
        return 1
    # Exclude pre-window frames and account for overshoot of the probe's
    # 100 ms polling sleep. Older probes only report the cumulative count.
    watch = re.search(r"watchFrames=(\d+) watchElapsedMs=([\d.]+)", probe_out)
    frames = int(watch.group(1) if watch else steady.group("frames"))
    seconds = (float(watch.group(2)) if watch else args.watch_ms) / 1000.0
    probe_fps = frames / seconds

    host_fps = [float(m.group("fps")) for m in
                (HOST_FPS_RE.match(line) for line in read_lines(host_log)) if m]
    host_fps = host_fps[1:] or host_fps  # drop the ramp-up second
    sim_line = next((SIM_RE.match(line) for line in reversed(read_lines(sim_log)) if SIM_RE.match(line)), None)

    print(f"\nprobe: {frames} frames in {seconds:.3f}s -> {probe_fps:.1f} fps "
          f"({steady.group('path')}, quality {steady.group('quality')}, nacks {steady.group('nacks')}, "
          f"lost {steady.group('lost_packets')})")
    if host_fps:
        print(f"host:  {args.fps} fps cap, {args.bitrate} Mbps cap, {args.codec}: "
              f"min {min(host_fps):.1f} / median {sorted(host_fps)[len(host_fps) // 2]:.1f} / max {max(host_fps):.1f} fps")
    if sim_line:
        print(f"sim:   {sim_line.group('fps')} fps over {sim_line.group('seconds')}s")

    ok = probe_fps >= args.min_fps and "PROBE PASS" in probe_out
    print(f"\nVIDEO-FPS {'PASS' if ok else 'FAIL'}: {probe_fps:.1f} fps against a {args.min_fps:g} fps floor")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
