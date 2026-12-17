#!/usr/bin/env python3
"""Verify a remoteflash Android APK signature with the SDK's apksigner.

Finds a signed APK in a publish directory (preferring *-Signed.apk), verifies
it with apksigner, rejects the Android debug certificate when --require-release
is set, and optionally checks the certificate SHA-256 pin. Outputs can be
appended to GitHub Actions' GITHUB_ENV and GITHUB_STEP_SUMMARY files.
"""

from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
from pathlib import Path

DEBUG_DN = "CN=Android Debug"


class VerifyError(RuntimeError):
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
        if (resolved / "build-tools").is_dir():
            return resolved
    raise VerifyError(
        "Android SDK not found (need build-tools/apksigner); "
        "set ANDROID_HOME/ANDROID_SDK_ROOT or pass --sdk"
    )


def version_key(name: str) -> tuple[tuple[int, int | str], ...]:
    parts: list[tuple[int, int | str]] = []
    for part in re.split(r"(\d+)", name):
        if not part:
            continue
        parts.append((0, int(part)) if part.isdigit() else (1, part))
    return tuple(parts)


def find_apksigner(sdk: Path) -> Path:
    build_tools = sdk / "build-tools"
    if not build_tools.is_dir():
        raise VerifyError(f"Android SDK has no build-tools directory: {build_tools}")
    names = ("apksigner.bat", "apksigner") if os.name == "nt" else ("apksigner", "apksigner.bat")
    versions = sorted((p for p in build_tools.iterdir() if p.is_dir()), key=lambda p: version_key(p.name), reverse=True)
    for version_dir in versions:
        for name in names:
            candidate = version_dir / name
            if candidate.is_file():
                return candidate
    raise VerifyError(f"apksigner not found in {build_tools}")


def run_apksigner(apksigner: Path, *args: str, timeout: float = 60.0) -> subprocess.CompletedProcess[str]:
    command = [str(apksigner), *args]
    if os.name == "nt" and apksigner.suffix.lower() == ".bat":
        command = ["cmd", "/c", str(apksigner), *args]
    try:
        return subprocess.run(
            command,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
        )
    except subprocess.TimeoutExpired as exc:
        raise VerifyError(f"apksigner timed out after {timeout:.0f}s") from exc
    except OSError as exc:
        raise VerifyError(f"failed to run apksigner '{apksigner}': {exc}") from exc


def apk_freshness(path: Path) -> tuple[float, str]:
    try:
        mtime = path.stat().st_mtime
    except OSError:
        mtime = 0.0
    return (mtime, str(path))


def select_apk(apksigner: Path, apk: Path | None, apk_dir: Path) -> Path:
    if apk is not None:
        if not apk.is_file():
            raise VerifyError(f"APK not found: {apk}")
        candidates = [apk]
    else:
        if not apk_dir.is_dir():
            raise VerifyError(f"APK directory not found: {apk_dir}")
        # Preserve the prefer -Signed rule, but check the newest candidate
        # first so an old APK left in the output directory is not picked.
        signed = sorted((p for p in apk_dir.rglob("*-Signed.apk") if p.is_file()), key=apk_freshness, reverse=True)
        everything = sorted((p for p in apk_dir.rglob("*.apk") if p.is_file()), key=apk_freshness, reverse=True)
        signed_set = set(signed)
        candidates = signed + [p for p in everything if p not in signed_set]
    for candidate in candidates:
        result = run_apksigner(apksigner, "verify", str(candidate))
        if result.returncode == 0:
            return candidate
    if apk is not None:
        result = run_apksigner(apksigner, "verify", str(apk))
        output = (result.stdout + result.stderr).strip()
        raise VerifyError(f"APK failed apksigner verification: {apk}\n{output}")
    if not candidates:
        raise VerifyError(f"no APK found in {apk_dir}")
    raise VerifyError(f"no signed APK was produced in {apk_dir}; candidates: {', '.join(map(str, candidates))}")


def parse_cert_digest(certs: str) -> str:
    marker = "certificate SHA-256 digest:"
    for line in certs.splitlines():
        if marker not in line:
            continue
        value = re.sub(r"[\s:]", "", line.split(marker, 1)[1]).lower()
        if re.fullmatch(r"[0-9a-f]{64}", value):
            return value
    raise VerifyError("could not read the certificate SHA-256 digest from apksigner")


def normalize_pin(value: str) -> str:
    return re.sub(r"[\s:]", "", value).lower()


def ensure_no_control_chars(value: str, label: str) -> None:
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in value):
        raise VerifyError(f"refusing to write {label} containing control characters")


def write_line(path: str, line: str) -> None:
    ensure_no_control_chars(line, "GitHub output")
    with open(path, "a", encoding="utf-8") as handle:
        handle.write(line + "\n")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    target = parser.add_mutually_exclusive_group()
    target.add_argument("--apk", type=Path, help="specific APK to verify")
    target.add_argument("--apk-dir", type=Path, default=None, help="publish output directory (default: build/android-apk)")
    parser.add_argument("--sdk", default=None, help="Android SDK root (default: ANDROID_HOME/ANDROID_SDK_ROOT)")
    parser.add_argument(
        "--require-release",
        action="store_true",
        help="reject the Android debug certificate (set when a release keystore was configured)",
    )
    parser.add_argument(
        "--cert-sha256",
        default=None,
        help="expected certificate SHA-256 (default: $ANDROID_CERT_SHA256); only enforced with --require-release",
    )
    parser.add_argument("--github-env", default=None, help="append APK_PATH=<path> to this GitHub env file")
    parser.add_argument("--summary", default=None, help="append the result message to this GitHub step summary file")
    args = parser.parse_args(argv)

    apk_dir = args.apk_dir if args.apk_dir is not None else Path("build/android-apk")
    pin = args.cert_sha256 if args.cert_sha256 is not None else os.environ.get("ANDROID_CERT_SHA256", "")
    try:
        sdk = find_sdk(args.sdk)
        apksigner = find_apksigner(sdk)
        apk = select_apk(apksigner, args.apk, apk_dir)
        certs_result = run_apksigner(apksigner, "verify", "--print-certs", str(apk))
        if certs_result.returncode != 0:
            raise VerifyError(
                f"apksigner --print-certs failed ({certs_result.returncode}): "
                f"{(certs_result.stdout + certs_result.stderr).strip()}"
            )
        certs = certs_result.stdout
        print(certs.replace("\r", ""), end="" if certs.endswith("\n") else "\n")
        digest = parse_cert_digest(certs)
        print(f"APK: {apk}")
        if args.require_release:
            if DEBUG_DN in certs:
                raise VerifyError("release build was signed with the debug key")
            normalized_pin = normalize_pin(pin)
            if normalized_pin and digest != normalized_pin:
                raise VerifyError(
                    f"APK certificate {digest} does not match ANDROID_CERT_SHA256 ({normalized_pin})"
                )
            message = f"Signed with the release key (SHA-256: {digest})"
        elif DEBUG_DN in certs:
            message = "Debug-signed APK: release keystore secrets are not configured"
        else:
            message = f"APK is signed with a non-debug key (SHA-256: {digest}); release keystore secrets are not configured"
        print(message)
        if args.github_env:
            ensure_no_control_chars(str(apk), "APK path")
        if args.summary:
            ensure_no_control_chars(message, "step summary text")
        if args.github_env:
            write_line(args.github_env, f"APK_PATH={apk}")
        if args.summary:
            write_line(args.summary, message)
    except VerifyError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
