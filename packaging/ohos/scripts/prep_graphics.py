#!/usr/bin/env python3
"""Verify SHA-256 hashes and binary-patch musl graphics .so files for HarmonyOS (libc.musl-aarch64.so.1 -> libc.so)."""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path

LOADER_BY_ABI = {
    "arm64-v8a": ("linux-musl-arm64", b"libc.musl-aarch64.so.1"),
    "x86_64": ("linux-musl-x64", b"libc.musl-x86_64.so.1"),
}


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def dynstr_span(readelf: Path, path: Path) -> tuple[int, int]:
    proc = subprocess.run(
        [str(readelf), "--section-headers", "--wide", str(path)],
        capture_output=True,
        text=True,
        check=True,
    )
    for line in proc.stdout.splitlines():
        if ".dynstr" in line and "STRTAB" in line:
            match = re.search(r"\.dynstr\s+STRTAB\s+[0-9a-f]+\s+([0-9a-f]+)\s+([0-9a-f]+)", line)
            if match:
                return int(match.group(1), 16), int(match.group(2), 16)
    raise SystemExit(f"ERROR: .dynstr section not found in {path}")


def patch_loader(readelf: Path, loader: bytes, src: Path, dst: Path) -> None:
    data = bytearray(src.read_bytes())
    off, length = dynstr_span(readelf, src)
    table = bytes(data[off : off + length])
    needle = loader + b"\0"
    idx = table.find(needle)
    if idx < 0:
        raise SystemExit(f"ERROR: loader string {loader!r} not found in {src}")
    if table.find(needle, idx + 1) >= 0:
        raise SystemExit(f"ERROR: multiple loader strings {loader!r} found in {src}")
    pos = off + idx
    data[pos : pos + len(needle)] = b"\0" * len(needle)
    data[pos : pos + 7] = b"libc.so"
    dst.write_bytes(bytes(data))


def main() -> None:
    script_dir = Path(__file__).resolve().parent
    ohos_dir = script_dir.parent

    parser = argparse.ArgumentParser(description="Stage and patch HarmonyOS graphics native libraries.")
    parser.add_argument("--abi", default="arm64-v8a", choices=sorted(LOADER_BY_ABI.keys()))
    parser.add_argument("--dest", type=Path, default=ohos_dir / "build" / "hap" / "entry" / "libs" / "arm64-v8a")
    parser.add_argument(
        "--nuget-root",
        type=Path,
        default=Path(os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget" / "packages"))),
    )
    parser.add_argument("--prebuilt-root", type=Path, default=ohos_dir / "prebuilt")
    parser.add_argument(
        "--native-root",
        type=Path,
        default=Path(
            os.environ.get(
                "OHOS_NATIVE_ROOT",
                "/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native",
            )
        ),
    )
    parser.add_argument("--lock", type=Path, default=script_dir / "graphics-packages.lock.json")
    args = parser.parse_args()

    rid, loader = LOADER_BY_ABI[args.abi]
    readelf = args.native_root / "llvm" / "bin" / "llvm-readelf"
    if not readelf.is_file():
        raise SystemExit(f"ERROR: llvm-readelf not found at {readelf}")

    lock = json.loads(args.lock.read_text(encoding="utf-8"))
    hashes: dict[str, str] = lock["hashes"][args.abi]
    args.dest.mkdir(parents=True, exist_ok=True)

    for fname, want in hashes.items():
        if fname == "libSkiaSharp.so":
            src = (
                args.nuget_root
                / lock["skiasharp"]["package"]
                / lock["skiasharp"]["version"]
                / "runtimes"
                / rid
                / "native"
                / fname
            )
        elif fname == "libHarfBuzzSharp.so":
            src = (
                args.nuget_root
                / lock["harfbuzzsharp"]["package"]
                / lock["harfbuzzsharp"]["version"]
                / "runtimes"
                / rid
                / "native"
                / fname
            )
        else:
            src = args.prebuilt_root / "native" / args.abi / fname

        if not src.is_file():
            raise SystemExit(f"ERROR: missing graphics library {src}")

        actual = sha256(src)
        if actual != want:
            raise SystemExit(f"ERROR: SHA-256 mismatch for {fname}: got {actual}, expected {want}")

        dst = args.dest / fname
        patch_loader(readelf, loader, src, dst)
        print(f"patched {fname} -> {dst}")

    print(f"OK: staged {len(hashes)} patched graphics libraries into {args.dest}")


if __name__ == "__main__":
    main()
