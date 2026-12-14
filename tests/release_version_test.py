"""Release builds read REMOTEFLASH_RELEASE_VERSION; local builds use the fallback.

Usage: release_version_test.py <cmake executable>
"""

import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ENV_VAR = "REMOTEFLASH_RELEASE_VERSION"


def env_with(version):
    env = dict(os.environ)
    env.pop(ENV_VAR, None)
    if version is not None:
        env[ENV_VAR] = version
    return env


def fallback_version():
    text = (ROOT / "CMakeLists.txt").read_text(encoding="utf-8")
    return re.search(r"^set\(REMOTEFLASH_FALLBACK_VERSION (\S+)\)", text, re.MULTILINE).group(1)


def version_tool(version):
    return subprocess.run(
        [sys.executable, str(ROOT / "tools" / "version.py"), "show"],
        env=env_with(version), capture_output=True, text=True,
    )


def cmake_version(cmake, version):
    """Configure a project that runs the root CMakeLists.txt version block."""
    text = (ROOT / "CMakeLists.txt").read_text(encoding="utf-8")
    header = text[: text.index("project(remoteflash")]
    with tempfile.TemporaryDirectory() as tmp:
        src = Path(tmp) / "src"
        src.mkdir()
        (src / "CMakeLists.txt").write_text(
            header
            + "project(remoteflash VERSION ${REMOTEFLASH_PROJECT_VERSION} LANGUAGES NONE)\n"
            + 'message(STATUS "remoteflash version=${PROJECT_VERSION}")\n',
            encoding="utf-8",
        )
        result = subprocess.run(
            [cmake, "-S", str(src), "-B", str(Path(tmp) / "build")],
            env=env_with(version), capture_output=True, text=True,
        )
        match = re.search(r"remoteflash version=(\S+)", result.stdout)
        return result.returncode, match.group(1) if match else None


def main():
    cmake = sys.argv[1] if len(sys.argv) > 1 else "cmake"
    fallback = fallback_version()
    failures = []

    for raw, expected in ((None, fallback), ("", fallback), ("1.2.3", "1.2.3"), ("v2.0.1", "2.0.1")):
        shown = version_tool(raw)
        if shown.returncode != 0 or shown.stdout.strip() != expected:
            failures.append(f"version.py show with {raw!r}: {shown.stdout.strip() or shown.stderr.strip()}")
        code, configured = cmake_version(cmake, raw)
        if code != 0 or configured != expected:
            failures.append(f"cmake with {raw!r}: exit {code}, version {configured}")

    for raw in ("bad", "1.02.3"):
        if version_tool(raw).returncode == 0:
            failures.append(f"version.py show accepted {raw!r}")
        code, _ = cmake_version(cmake, raw)
        if code == 0:
            failures.append(f"cmake accepted {raw!r}")

    for failure in failures:
        print(f"FAIL: {failure}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
