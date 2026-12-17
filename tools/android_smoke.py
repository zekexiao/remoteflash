#!/usr/bin/env python3
"""Headless Android emulator smoke test for a remoteflash APK.

Starts an Android emulator without a window, installs the APK, resolves and
launches its launcher activity, then checks that the app process is alive, the
activity is resumed, and logcat has no FATAL EXCEPTION for the package. The
emulator process is stopped when the check finishes, fails, or times out.

Requires the Android SDK (platform-tools/adb and emulator) and an existing AVD
whose system image matches the APK ABI (x86_64 here). It does not need a host
or relay service.
"""

from __future__ import annotations

import argparse
import os
import re
import socket
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path

DEFAULT_PACKAGE = "com.remoteflash.avalonia"


class SmokeError(RuntimeError):
    pass


def find_sdk(explicit: str | None) -> Path:
    candidates: list[Path] = []
    if explicit:
        candidates.append(Path(explicit))
    for env_name in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        value = os.environ.get(env_name)
        if value:
            candidates.append(Path(value))
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        candidates.append(Path(local_app_data) / "Android" / "Sdk")
    home = Path.home()
    candidates.extend((home / "Android" / "Sdk", home / "Library" / "Android" / "sdk"))
    seen: set[Path] = set()
    for candidate in candidates:
        try:
            resolved = candidate.resolve()
        except OSError:
            continue
        if resolved in seen:
            continue
        seen.add(resolved)
        if (resolved / "platform-tools").is_dir() and (resolved / "emulator").is_dir():
            return resolved
    raise SmokeError(
        "Android SDK not found (need platform-tools/adb and emulator); "
        "set ANDROID_HOME/ANDROID_SDK_ROOT or pass --sdk"
    )


def sdk_exe(sdk: Path, relative: str) -> Path:
    path = sdk / relative
    candidates = [path.with_name(path.name + ".exe"), path] if os.name == "nt" else [path]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    raise SmokeError(f"required Android SDK tool not found: {path}")


def pick_emulator_port() -> int:
    for port in range(5554, 5586, 2):
        free = True
        for candidate in (port, port + 1):
            with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
                try:
                    sock.bind(("127.0.0.1", candidate))
                except OSError:
                    free = False
                    break
        if free:
            return port
    raise SmokeError("no free emulator console/adb port in 5554-5584")


def run_command(args: list[str], timeout: float) -> subprocess.CompletedProcess[str]:
    try:
        return subprocess.run(
            args,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=max(1.0, timeout),
        )
    except subprocess.TimeoutExpired as exc:
        raise SmokeError(f"command timed out after {timeout:.0f}s: {' '.join(args)}") from exc
    except OSError as exc:
        raise SmokeError(f"failed to run {args[0]}: {exc}") from exc


def adb(
    adb_path: Path,
    serial: str,
    *args: str,
    timeout: float,
    check: bool = False,
) -> subprocess.CompletedProcess[str]:
    result = run_command([str(adb_path), "-s", serial, *args], timeout)
    if check and result.returncode != 0:
        output = (result.stdout + result.stderr).strip()
        raise SmokeError(f"adb {' '.join(args)} failed ({result.returncode}): {output}")
    return result


def require_remaining(deadline: float, phase: str) -> float:
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise SmokeError(f"timed out before {phase}")
    return remaining


def verify_apk_abi(apk: Path) -> None:
    if not apk.is_file():
        raise SmokeError(f"APK not found: {apk}")
    try:
        with zipfile.ZipFile(apk) as archive:
            entries = archive.namelist()
    except zipfile.BadZipFile as exc:
        raise SmokeError(f"not a valid APK (zip): {apk}") from exc
    abis = sorted({entry.split("/")[1] for entry in entries if entry.startswith("lib/") and entry.count("/") >= 2})
    if "x86_64" not in abis:
        found = ", ".join(abis) if abis else "none"
        raise SmokeError(
            f"APK has no x86_64 native libraries (found: {found}); "
            "build with -p:RuntimeIdentifier=android-x64 and lib/x86_64/libremoteflash_ffi.so"
        )
    if "lib/x86_64/libremoteflash_ffi.so" not in entries:
        raise SmokeError("APK has x86_64 libraries but no lib/x86_64/libremoteflash_ffi.so")


def wait_for_boot(
    adb_path: Path,
    serial: str,
    proc: subprocess.Popen[bytes],
    deadline: float,
) -> None:
    while True:
        if proc.poll() is not None:
            raise SmokeError(f"emulator exited during boot with code {proc.returncode}")
        remaining = require_remaining(deadline, "emulator boot")
        try:
            result = adb(adb_path, serial, "shell", "getprop", "sys.boot_completed", timeout=min(10.0, remaining))
        except SmokeError:
            result = None
        if result is not None and result.returncode == 0 and result.stdout.strip() == "1":
            break
        time.sleep(min(2.0, max(0.2, deadline - time.monotonic())))


def resolve_launcher(adb_path: Path, serial: str, package: str, timeout: float) -> str:
    result = adb(
        adb_path,
        serial,
        "shell",
        "cmd",
        "package",
        "resolve-activity",
        "--brief",
        "-a",
        "android.intent.action.MAIN",
        "-c",
        "android.intent.category.LAUNCHER",
        package,
        timeout=timeout,
    )
    for line in result.stdout.splitlines():
        candidate = line.strip()
        if candidate.startswith(package + "/") and "/" in candidate:
            return candidate
    output = (result.stdout + result.stderr).strip()
    raise SmokeError(f"could not resolve launcher activity for {package}: {output}")


def resumed_activity(output: str, package: str) -> bool:
    for line in output.splitlines():
        if package in line and "ResumedActivity" in line:
            return True
    return False


def find_package_fatal(logcat: str, package: str) -> str | None:
    lines = logcat.splitlines()
    process_re = re.compile(rf"Process:\s*{re.escape(package)}(?:\b|,)")
    for index, line in enumerate(lines):
        if "FATAL EXCEPTION" not in line:
            continue
        window = lines[index : index + 12]
        if any(process_re.search(entry) for entry in window):
            return "\n".join(window)
    return None


def read_tail(path: Path, max_bytes: int = 4000) -> str:
    try:
        data = path.read_bytes()
    except OSError:
        return ""
    return data[-max_bytes:].decode("utf-8", errors="replace").strip()


def stop_emulator(adb_path: Path, serial: str, proc: subprocess.Popen[bytes] | None) -> None:
    try:
        adb(adb_path, serial, "emu", "kill", timeout=8.0)
    except SmokeError:
        pass
    if proc is None:
        return
    try:
        proc.wait(timeout=10.0)
        return
    except subprocess.TimeoutExpired:
        pass
    except OSError:
        pass
    if os.name == "nt":
        try:
            subprocess.run(
                ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
                capture_output=True,
                timeout=10.0,
            )
        except (OSError, subprocess.TimeoutExpired):
            pass
    try:
        still_running = proc.poll() is None
    except OSError:
        still_running = False
    if still_running:
        try:
            proc.terminate()
        except OSError:
            pass
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
            except OSError:
                pass
            try:
                proc.wait(timeout=5.0)
            except (subprocess.TimeoutExpired, OSError):
                pass
        except OSError:
            pass


def run_smoke(
    apk: Path,
    avd: str,
    sdk: Path,
    package: str,
    timeout_seconds: float,
    settle_seconds: float,
) -> None:
    verify_apk_abi(apk)
    adb_path = sdk_exe(sdk, "platform-tools/adb")
    emulator_path = sdk_exe(sdk, "emulator/emulator")
    port = pick_emulator_port()
    serial = f"emulator-{port}"
    deadline = time.monotonic() + timeout_seconds
    log_fd, log_name = tempfile.mkstemp(prefix="remoteflash-android-smoke-", suffix=".log")
    os.close(log_fd)
    log_path = Path(log_name)
    proc: subprocess.Popen[bytes] | None = None
    log_file = log_path.open("wb")
    try:
        try:
            run_command([str(adb_path), "start-server"], timeout=30.0)
        except SmokeError:
            pass
        emulator_cmd = [
            str(emulator_path),
            "-avd",
            avd,
            "-port",
            str(port),
            "-no-window",
            "-no-audio",
            "-no-boot-anim",
            "-gpu",
            "swiftshader_indirect",
            "-no-snapshot-save",
        ]
        proc = subprocess.Popen(
            emulator_cmd,
            stdout=log_file,
            stderr=subprocess.STDOUT,
            stdin=subprocess.DEVNULL,
        )
        print(f"starting: {' '.join(emulator_cmd)}", flush=True)
        wait_for_boot(adb_path, serial, proc, deadline)
        print(f"booted: {serial}", flush=True)

        for wake_args in (("shell", "input", "keyevent", "KEYCODE_WAKEUP"), ("shell", "wm", "dismiss-keyguard")):
            try:
                adb(adb_path, serial, *wake_args, timeout=min(10.0, require_remaining(deadline, "wake")))
            except SmokeError:
                pass

        uninstall = adb(
            adb_path,
            serial,
            "uninstall",
            package,
            timeout=min(60.0, require_remaining(deadline, "uninstall")),
        )
        print(f"uninstall: {uninstall.stdout.strip() or 'not installed'}", flush=True)
        install = adb(
            adb_path,
            serial,
            "install",
            str(apk.resolve()),
            timeout=min(180.0, require_remaining(deadline, "install")),
        )
        install_output = (install.stdout + install.stderr).strip()
        if install.returncode != 0 or "Success" not in install_output:
            raise SmokeError(f"adb install failed ({install.returncode}): {install_output}")
        print("install: Success", flush=True)

        component = resolve_launcher(
            adb_path, serial, package, timeout=min(30.0, require_remaining(deadline, "resolve launcher"))
        )
        print(f"launcher: {component}", flush=True)
        adb(adb_path, serial, "logcat", "-c", timeout=min(15.0, require_remaining(deadline, "clear logcat")))
        start = adb(
            adb_path,
            serial,
            "shell",
            "am",
            "start",
            "-W",
            "-n",
            component,
            timeout=min(60.0, require_remaining(deadline, "start activity")),
        )
        start_output = (start.stdout + start.stderr).strip()
        if start.returncode != 0 or "Error" in start_output:
            raise SmokeError(f"am start failed ({start.returncode}): {start_output}")
        print(start_output.replace("\r", ""), flush=True)

        resumed = False
        pid = ""
        launch_deadline = min(deadline, time.monotonic() + 30.0)
        while time.monotonic() < launch_deadline:
            remaining = max(1.0, launch_deadline - time.monotonic())
            pid_result = adb(adb_path, serial, "shell", "pidof", package, timeout=min(10.0, remaining))
            pid = pid_result.stdout.strip()
            activities = adb(
                adb_path,
                serial,
                "shell",
                "dumpsys",
                "activity",
                "activities",
                timeout=min(15.0, remaining),
            )
            resumed = resumed_activity(activities.stdout, package)
            if pid and resumed:
                break
            time.sleep(min(0.5, max(0.0, launch_deadline - time.monotonic())))
        if not pid or not resumed:
            problems = []
            if not pid:
                problems.append(f"process {package} is not running")
            if not resumed:
                problems.append(f"dumpsys activity activities has no resumed {package}")
            detail = ""
            try:
                logcat = adb(
                    adb_path,
                    serial,
                    "logcat",
                    "-d",
                    "-v",
                    "threadtime",
                    timeout=min(15.0, require_remaining(deadline, "read logcat")),
                ).stdout
                fatal = find_package_fatal(logcat, package)
                if fatal:
                    detail = f"\nlogcat FATAL EXCEPTION:\n{fatal}"
            except SmokeError:
                pass
            raise SmokeError(f"{'; '.join(problems)} after launch{detail}")

        if settle_seconds > 0:
            time.sleep(min(settle_seconds, require_remaining(deadline, "settle")))

        pid_result = adb(adb_path, serial, "shell", "pidof", package, timeout=min(10.0, require_remaining(deadline, "pid check")))
        pid = pid_result.stdout.strip()
        if not pid:
            raise SmokeError(f"app process is not running after launch ({package})")
        activities = adb(
            adb_path,
            serial,
            "shell",
            "dumpsys",
            "activity",
            "activities",
            timeout=min(15.0, require_remaining(deadline, "dumpsys activity")),
        )
        resumed = resumed_activity(activities.stdout, package)
        if not resumed:
            raise SmokeError(f"dumpsys activity activities has no resumed {package}")
        logcat = adb(
            adb_path,
            serial,
            "logcat",
            "-d",
            "-v",
            "threadtime",
            timeout=min(30.0, require_remaining(deadline, "read logcat")),
        ).stdout
        fatal = find_package_fatal(logcat, package)
        if fatal:
            raise SmokeError(f"logcat contains FATAL EXCEPTION for {package}:\n{fatal}")
        print(f"pid: {pid}", flush=True)
        print(f"resumed: {package}", flush=True)
        print(f"logcat: no FATAL EXCEPTION for {package}", flush=True)
        print("android emulator smoke test passed", flush=True)
    except SmokeError as exc:
        tail = read_tail(log_path)
        if tail:
            raise SmokeError(f"{exc}\nemulator log tail:\n{tail}") from exc
        raise
    finally:
        log_file.close()
        stop_emulator(adb_path, serial, proc)
        try:
            log_path.unlink(missing_ok=True)
        except OSError:
            pass


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path, help="x86_64 APK to install and launch")
    parser.add_argument("--avd", default=os.environ.get("ANDROID_AVD"), help="AVD name (default: $ANDROID_AVD)")
    parser.add_argument("--sdk", default=None, help="Android SDK root (default: ANDROID_HOME/ANDROID_SDK_ROOT)")
    parser.add_argument("--package", default=DEFAULT_PACKAGE, help=f"application id (default: {DEFAULT_PACKAGE})")
    parser.add_argument("--timeout", type=float, default=300.0, help="total timeout in seconds (default: 300)")
    parser.add_argument("--settle", type=float, default=5.0, help="seconds to wait after launch before checks (default: 5)")
    args = parser.parse_args(argv)
    if not args.avd:
        parser.error("--avd is required (or set ANDROID_AVD)")
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    if args.settle < 0:
        parser.error("--settle must not be negative")
    try:
        sdk = find_sdk(args.sdk)
        run_smoke(args.apk, args.avd, sdk, args.package, args.timeout, args.settle)
    except SmokeError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("interrupted", file=sys.stderr)
        return 130
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
