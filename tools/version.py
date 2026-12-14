#!/usr/bin/env python3
"""Release version helpers.

The release workflow sets REMOTEFLASH_RELEASE_VERSION for every build job;
CMake, avalonia/Directory.Build.props (client assembly, Android display version
and versionCode) and the installer script read it from the environment, so CI
never rewrites sources. Without it they fall back to REMOTEFLASH_FALLBACK_VERSION
in the root CMakeLists.txt. `show` prints the effective version, `validate`
checks a dispatched version, and `bump` updates the fallback in CMakeLists.txt
and the Inno Setup default.
"""

from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CMAKE = ROOT / "CMakeLists.txt"
ISS = ROOT / "tools" / "installer" / "remoteflash.iss"
ANDROID = ROOT / "avalonia" / "src" / "RemoteFlash.Android" / "RemoteFlash.Android.csproj"

NUMBER = r"(?:0|[1-9][0-9]*)"
VERSION = rf"{NUMBER}\.{NUMBER}\.{NUMBER}"
CMAKE_RE = re.compile(rf"^(set\(REMOTEFLASH_FALLBACK_VERSION )({VERSION})(?=\))", re.MULTILINE)
ENV_VAR = "REMOTEFLASH_RELEASE_VERSION"
ISS_DEFAULT_RE = re.compile(rf'(#define AppVersion ")({VERSION})(")')
# The installer must derive its numeric file version from AppVersion rather
# than hardcoding one, so this line is checked structurally, not bumped.
ISS_INFO_RE = re.compile(r"^VersionInfoVersion=\{#[A-Za-z]+\}\.\d+[ \t]*\r?$", re.MULTILINE)
# Both Android versions come from Directory.Build.props, which applies the
# same environment/fallback rule; a literal here would drift from the client.
ANDROID_VERSION_RE = re.compile(r"<ApplicationVersion>\$\(RemoteflashAndroidVersionCode\)</ApplicationVersion>")
ANDROID_DISPLAY_RE = re.compile(r"<ApplicationDisplayVersion>\$\(RemoteflashVersion\)</ApplicationDisplayVersion>")
TAG_RE = re.compile(rf"^v({VERSION})$")


def android_version_code(version: str) -> int:
    """Map x.y.z to a monotonic Android versionCode.

    Version names here are tiny, so major * 10000 + minor * 100 + patch is
    easy to read in the manifest while leaving room for 99 minor/patch steps.
    """
    major, minor, patch = (int(field) for field in version.split("."))
    if minor > 99 or patch > 99:
        raise SystemExit(f"error: version {version} cannot be encoded as an Android versionCode")
    return major * 10000 + minor * 100 + patch


def _read(path: Path) -> str:
    with path.open(encoding="utf-8", newline="") as handle:
        return handle.read()


def _write(path: Path, text: str) -> None:
    with path.open("w", encoding="utf-8", newline="") as handle:
        handle.write(text)


def cmake_version() -> str:
    match = CMAKE_RE.search(_read(CMAKE))
    if not match:
        raise SystemExit(f"error: cannot find REMOTEFLASH_FALLBACK_VERSION in {CMAKE}")
    return match.group(2)


def effective_version() -> str:
    raw = os.environ.get(ENV_VAR, "").strip()
    return _normalize_version(raw) if raw else cmake_version()


def _check_tag(tag: str) -> list[str]:
    tag_match = TAG_RE.match(tag)
    if not tag_match:
        return [f"tag '{tag}' is not vMAJOR.MINOR.PATCH"]

    expected = effective_version()
    fallback = cmake_version()
    problems: list[str] = []
    if tag_match.group(1) != expected:
        problems.append(f"tag says {tag_match.group(1)}, the build version is {expected}")

    iss = _read(ISS)
    default = ISS_DEFAULT_RE.search(iss)
    if not default:
        problems.append("remoteflash.iss has no AppVersion default")
    elif default.group(2) != fallback:
        problems.append(
            f"remoteflash.iss AppVersion default says {default.group(2)}, CMakeLists.txt says {fallback}"
        )

    info = ISS_INFO_RE.search(iss)
    if not info:
        problems.append("remoteflash.iss must derive VersionInfoVersion from {#AppVersion}")

    android = _read(ANDROID)
    if not ANDROID_DISPLAY_RE.search(android):
        problems.append(
            "RemoteFlash.Android.csproj ApplicationDisplayVersion must be $(RemoteflashVersion), "
            "which avalonia/Directory.Build.props sets"
        )
    if not ANDROID_VERSION_RE.search(android):
        problems.append(
            "RemoteFlash.Android.csproj ApplicationVersion must be $(RemoteflashAndroidVersionCode), "
            "which avalonia/Directory.Build.props sets"
        )

    return problems


def _next_version(current: str, part: str) -> str:
    major, minor, patch = (int(field) for field in current.split("."))
    if part == "major":
        major, minor, patch = major + 1, 0, 0
    elif part == "minor":
        minor, patch = minor + 1, 0
    else:
        patch += 1
    return f"{major}.{minor}.{patch}"


def _bump(version: str) -> list[str]:
    changed: list[str] = []

    for path, pattern, rebuild in (
        (CMAKE, CMAKE_RE, lambda m: m.group(1) + version),
        (ISS, ISS_DEFAULT_RE, lambda m: m.group(1) + version + m.group(3)),
    ):
        text = _read(path)
        updated, count = pattern.subn(rebuild, text, count=1)
        if not count:
            raise SystemExit(f"error: cannot update the version in {path}")
        if updated != text:
            _write(path, updated)
            if path.name not in changed:
                changed.append(path.name)

    return changed


def _normalize_version(raw: str) -> str:
    version = raw.strip()
    if version.startswith("v"):
        version = version[1:]
    if not re.fullmatch(VERSION, version):
        raise SystemExit(f"error: '{raw}' is not MAJOR.MINOR.PATCH (optional leading 'v')")
    android_version_code(version)
    return version


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("show", help=f"print the build version ({ENV_VAR}, else the CMakeLists.txt fallback)")

    validate_parser = sub.add_parser("validate", help="validate and normalize a release version (x.y.z or vx.y.z)")
    validate_parser.add_argument("version")

    check_parser = sub.add_parser("check", help="verify a vX.Y.Z tag against the build version and every source")
    check_parser.add_argument("tag")

    bump_parser = sub.add_parser("bump", help="write a new fallback version (major/minor/patch or x.y.z) to the sources")
    bump_parser.add_argument("version")

    args = parser.parse_args(argv)

    if args.command == "show":
        print(effective_version())
        return 0

    if args.command == "validate":
        print(_normalize_version(args.version))
        return 0

    if args.command == "check":
        problems = _check_tag(args.tag)
        if problems:
            for problem in problems:
                print(f"error: {problem}", file=sys.stderr)
            return 1
        print(f"version {effective_version()} matches {args.tag}")
        return 0

    version = args.version
    if version in ("major", "minor", "patch"):
        version = _next_version(cmake_version(), version)
    if not re.fullmatch(VERSION, version):
        print(f"error: '{args.version}' is not MAJOR.MINOR.PATCH or major/minor/patch", file=sys.stderr)
        return 1

    # Running bump with the current version is the repair path for a source
    # that drifted; it rewrites the mismatching files without touching others.
    changed = _bump(version)
    if not changed:
        print(f"version is already {version}")
        return 0

    print(f"updated {', '.join(changed)} to {version}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
