#!/usr/bin/env python3
"""Assemble an unsigned/ad-hoc-signed macOS remoteflash.app zip.

The publish directory must already be a complete self-contained layout containing
remoteflash and libremoteflash_ffi.dylib. Distribution signing/notarization is
intentionally separate; CI ad-hoc signs so arm64 runs consistently.
"""

from __future__ import annotations

import argparse
import plistlib
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ICON_SOURCE = Path("avalonia/src/RemoteFlash.App/Assets/appicon.png")


def run(*args: str) -> None:
    done = subprocess.run(args, text=True, capture_output=True)
    if done.returncode != 0:
        raise SystemExit(f"error: {' '.join(args)} failed:\n{done.stdout}{done.stderr}")


def write_icon(resources: Path) -> None:
    if not ICON_SOURCE.is_file():
        return
    with tempfile.TemporaryDirectory() as temp:
        iconset = Path(temp) / "appicon.iconset"
        iconset.mkdir()
        for size in (16, 32, 128, 256, 512):
            for scale, suffix in ((1, ""), (2, "@2x")):
                pixels = size * scale
                if pixels > 1024:
                    continue
                target = iconset / f"icon_{size}x{size}{suffix}.png"
                run("sips", "-z", str(pixels), str(pixels), str(ICON_SOURCE), "--out", str(target))
        run("iconutil", "-c", "icns", str(iconset), "-o", str(resources / "appicon.icns"))


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish_dir", type=Path)
    parser.add_argument("output_zip", type=Path)
    parser.add_argument("--version", required=True)
    args = parser.parse_args(argv)

    publish = args.publish_dir.resolve()
    exe = publish / "remoteflash"
    ffi = publish / "libremoteflash_ffi.dylib"
    if not exe.is_file() or not ffi.is_file():
        raise SystemExit(f"error: {publish} must contain remoteflash and libremoteflash_ffi.dylib")

    output_zip = args.output_zip.resolve()
    output_zip.parent.mkdir(parents=True, exist_ok=True)
    if output_zip.exists():
        output_zip.unlink()

    with tempfile.TemporaryDirectory() as temp:
        app = Path(temp) / "remoteflash.app"
        contents = app / "Contents"
        macos = contents / "MacOS"
        resources = contents / "Resources"
        shutil.copytree(publish, macos)
        resources.mkdir()
        exe_in_app = macos / "remoteflash"
        exe_in_app.chmod(0o755)
        write_icon(resources)
        plist = {
            "CFBundleName": "remoteflash",
            "CFBundleDisplayName": "remoteflash",
            "CFBundleIdentifier": "com.remoteflash.avalonia",
            "CFBundleExecutable": "remoteflash",
            "CFBundleIconFile": "appicon",
            "CFBundlePackageType": "APPL",
            "CFBundleShortVersionString": args.version,
            "CFBundleVersion": args.version,
            "LSMinimumSystemVersion": "14.0",
            "NSHighResolutionCapable": True,
            "CFBundleURLTypes": [
                {
                    "CFBundleURLName": "com.remoteflash.avalonia",
                    "CFBundleURLSchemes": ["remoteflash"],
                }
            ],
        }
        with (contents / "Info.plist").open("wb") as stream:
            plistlib.dump(plist, stream)
        run("codesign", "--force", "--deep", "--sign", "-", str(app))
        run("ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", str(app), str(output_zip))

    digest = subprocess.run(["shasum", "-a", "256", output_zip.name], cwd=output_zip.parent, text=True,
                            capture_output=True)
    if digest.returncode != 0:
        raise SystemExit(f"error: shasum failed:\n{digest.stderr}")
    checksum = output_zip.with_name(output_zip.name + ".sha256")
    checksum.write_text(digest.stdout, encoding="utf-8")
    print(output_zip)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
