#!/usr/bin/env python3
"""Archive the Swift sources and Finder build command without requiring macOS."""

import argparse
from pathlib import Path
from stat import S_IFREG
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
MACOS = ROOT / "macos"
PREFIX = "WeChatOverlay-macos-source"
ENTRY = b"""#!/bin/bash
set -euo pipefail
here="$(cd -- "$(dirname -- "$0")" && pwd -P)"
exec /bin/bash "$here/macos/Build and Open.command" "$@"
"""


def add_file(archive: ZipFile, name: str, data: bytes, executable: bool = False) -> None:
    info = ZipInfo(f"{PREFIX}/{name}")
    info.create_system = 3
    info.external_attr = (S_IFREG | (0o755 if executable else 0o644)) << 16
    info.compress_type = ZIP_DEFLATED
    archive.writestr(info, data)


def package(output: Path) -> Path:
    files = [
        ROOT / "README.md",
        ROOT / "LICENSE",
        MACOS / "Build and Open.command",
        MACOS / "Info.plist",
        MACOS / "Package.swift",
        MACOS / "package.sh",
    ]
    source_files = sorted(MACOS.joinpath("Sources").rglob("*.swift"))
    if not source_files:
        raise FileNotFoundError("No Swift sources found in macos/Sources")
    files.extend(source_files)
    files.extend(sorted(MACOS.joinpath("Tests").rglob("*.swift")))
    data = [(path.relative_to(ROOT).as_posix(), path.read_bytes()) for path in files]
    output.mkdir(parents=True, exist_ok=True)
    destination = output / f"{PREFIX}.zip"
    with ZipFile(destination, "w") as archive:
        add_file(archive, "Build-Mac.command", ENTRY, executable=True)
        for name, content in data:
            add_file(archive, name, content, name.endswith((".command", ".sh")))
    return destination


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output_directory", type=Path, nargs="?", default=ROOT / "dist")
    print(package(parser.parse_args().output_directory.resolve()))


if __name__ == "__main__":
    main()
