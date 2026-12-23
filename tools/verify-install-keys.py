#!/usr/bin/env python3
"""Verifies ECDSA P-256 update manifest public keys across Octopus and Octopus-Server.

    python3 tools/verify-install-keys.py [--server-repo ../Octopus-Server]
"""
import argparse
import base64
import os
import re
import sys

P256_SPKI_PREFIX = bytes([
    0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01,
    0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
])
KEY_RE = re.compile(r'"(MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE[A-Za-z0-9+/=]+)"')


def read_keys(path: str) -> list[str]:
    with open(path, encoding="utf-8") as f:
        return KEY_RE.findall(f.read())


def validate_spki(key_b64: str, source: str) -> None:
    raw = base64.b64decode(key_b64)
    if len(raw) != 91 or not raw.startswith(P256_SPKI_PREFIX):
        raise ValueError(f"Invalid ECDSA P-256 uncompressed SPKI key in {source}: len={len(raw)}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify ECDSA P-256 public key consistency")
    parser.add_argument("--server-repo", default="../Octopus-Server", help="Optional path to sibling Octopus-Server repo")
    args = parser.parse_args()

    root = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
    client_path = os.path.join(root, "src", "Octopus.Updates", "UpdateEndpoints.cs")
    client_keys = read_keys(client_path)
    if not client_keys:
        print(f"error: no P-256 public keys found in {client_path}", file=sys.stderr)
        return 1
    for k in client_keys:
        validate_spki(k, client_path)
    print(f"ok: {len(client_keys)} valid P-256 key(s) in {client_path}")

    server_path = os.path.abspath(os.path.join(root, args.server_repo, "src", "Octopus.Server.Releases", "ReleasesOptions.cs"))
    if os.path.isfile(server_path):
        server_keys = read_keys(server_path)
        for k in server_keys:
            validate_spki(k, server_path)
        if server_keys != client_keys:
            print(f"error: public key mismatch between {client_path} and {server_path}", file=sys.stderr)
            return 1
        print(f"ok: {server_path} matches UpdateEndpoints.PublicKeys")
    else:
        print(f"info: sibling server repo not present at {server_path}; validated client keys only")

    return 0


if __name__ == "__main__":
    sys.exit(main())
