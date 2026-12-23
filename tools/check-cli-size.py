#!/usr/bin/env python3
"""Enforces the CLI archive size budget in CI (design/cli/01 §1.3).

    python3 tools/check-cli-size.py --dist dist [--warn-mb 14] [--max-mb 18]
"""
import argparse
import os
import re
import sys

CLI_ARCHIVE = re.compile(r"^Octopus-Cli-[^/\\]+-(win|osx|linux)-[a-z0-9]+\.(tar\.gz|zip)$")


def main() -> int:
    parser = argparse.ArgumentParser(description="Check Octopus CLI release archive size budget")
    parser.add_argument("--dist", required=True, help="Directory containing built release artifacts")
    parser.add_argument("--warn-mb", type=float, default=14.0, help="Warning threshold in MiB")
    parser.add_argument("--max-mb", type=float, default=18.0, help="Hard failure threshold in MiB")
    args = parser.parse_args()

    found = sorted(f for f in os.listdir(args.dist) if CLI_ARCHIVE.match(f))
    if not found:
        print(f"::error::No Octopus-Cli archive found in {args.dist}", file=sys.stderr)
        return 1

    failed = False
    for name in found:
        path = os.path.join(args.dist, name)
        size_bytes = os.path.getsize(path)
        size_mb = size_bytes / (1024 * 1024)
        print(f"{name}: {size_mb:.2f} MiB ({size_bytes:,} bytes)")
        if size_mb > args.max_mb:
            print(f"::error::{name} is {size_mb:.2f} MiB, exceeding the {args.max_mb:.1f} MiB budget!", file=sys.stderr)
            failed = True
        elif size_mb > args.warn_mb:
            print(f"::warning::{name} is {size_mb:.2f} MiB (above {args.warn_mb:.1f} MiB warning threshold).")

    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
