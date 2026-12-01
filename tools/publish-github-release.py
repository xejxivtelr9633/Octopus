#!/usr/bin/env python3
"""Publishes one platform job's files to the GitHub release of a tag, without waiting for the other platforms.

    tools/publish-github-release.py --tag v1.2.1112 --dist dist --repo AIDotNet/Octopus [--notes-file notes.md] [--key key.pem]

Every platform job runs this on its own files (<dist> holds only that job's packages). It
  1. creates the release when it is the first (or finds the one another job just created),
  2. uploads <dist>'s files (--clobber: a re-run replaces them),
  3. with --key, merges this job's packages into update.json + update.json.sig of the release and uploads them.

Jobs of one release merge concurrently and GitHub has no compare-and-swap, so after uploading a job waits a moment and checks
that its own packages are still listed in the manifest; if another job's upload overwrote it, it merges again. The wait is
longer than an upload takes, so a manifest that lost an entry is always noticed by the job that owns the entry.
Needs the gh CLI (GH_TOKEN) and, for signing, openssl.
"""
import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
MANIFEST = "update.json"
SIGNATURE = "update.json.sig"
SETTLE_SECONDS = int(os.environ.get("OCTOPUS_MANIFEST_SETTLE_SECONDS", "20"))
ATTEMPTS = 6


def gh(*args: str, check: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(["gh", *args], check=check, capture_output=True, text=True)


def release_exists(tag: str, repo: str) -> bool:
    return gh("release", "view", tag, "--repo", repo, check=False).returncode == 0


def ensure_release(tag: str, repo: str, notes_file: str | None) -> None:
    if release_exists(tag, repo):
        return
    cmd = ["release", "create", tag, "--repo", repo, "--title", tag, "--verify-tag"]
    if "-" in tag:
        cmd.append("--prerelease")
    if notes_file and os.path.isfile(notes_file) and os.path.getsize(notes_file) > 0:
        cmd += ["--notes-file", notes_file]
    else:
        cmd.append("--generate-notes")
    created = gh(*cmd, check=False)
    if created.returncode != 0 and not release_exists(tag, repo):
        # Not "another job was first": a real failure.
        raise RuntimeError(f"gh release create failed: {created.stderr.strip()}")
    print(f"release {tag} ready")


def upload(tag: str, repo: str, paths: list[str]) -> None:
    for start in range(0, len(paths), 4):
        batch = paths[start:start + 4]
        gh("release", "upload", tag, *batch, "--repo", repo, "--clobber")
        print("uploaded " + ", ".join(os.path.basename(p) for p in batch))


def fetch_manifest(tag: str, repo: str, folder: str) -> str | None:
    """The release's update.json saved into folder, or None when it has none. A failed download is an error, never 'none'."""
    listing = json.loads(gh("release", "view", tag, "--repo", repo, "--json", "assets").stdout)
    if not any(a.get("name") == MANIFEST for a in listing.get("assets", [])):
        return None
    gh("release", "download", tag, "--repo", repo, "--pattern", MANIFEST, "--dir", folder, "--clobber")
    return os.path.join(folder, MANIFEST)


def read_assets(path: str | None) -> dict:
    if path is None:
        return {}
    with open(path, encoding="utf-8") as f:
        return json.load(f).get("assets", {})


def merge_manifest(tag: str, repo: str, dist: str, key: str) -> None:
    script = os.path.join(HERE, "make-update-manifest.py")
    with tempfile.TemporaryDirectory(prefix="octopus-gh-manifest-") as tmp:
        mine_dir = os.path.join(tmp, "mine")
        subprocess.run([sys.executable, script, "--tag", tag, "--dist", dist, "--repo", repo, "--out", mine_dir], check=True)
        mine = read_assets(os.path.join(mine_dir, MANIFEST))

        for attempt in range(1, ATTEMPTS + 1):
            current_dir = os.path.join(tmp, f"current{attempt}")
            os.makedirs(current_dir)
            current = fetch_manifest(tag, repo, current_dir)
            out_dir = os.path.join(tmp, f"out{attempt}")
            cmd = [sys.executable, script, "--tag", tag, "--dist", dist, "--repo", repo, "--out", out_dir, "--key", key]
            if current:
                cmd += ["--merge-with", current]
            subprocess.run(cmd, check=True)
            upload(tag, repo, [os.path.join(out_dir, MANIFEST), os.path.join(out_dir, SIGNATURE)])

            time.sleep(SETTLE_SECONDS)
            check_dir = os.path.join(tmp, f"check{attempt}")
            os.makedirs(check_dir)
            listed = read_assets(fetch_manifest(tag, repo, check_dir))
            if all(listed.get(target, {}).get("sha256") == entry["sha256"] for target, entry in mine.items()):
                print(f"update.json lists {', '.join(sorted(listed))}")
                return
            print(f"update.json lost {', '.join(sorted(mine))} to a concurrent merge (attempt {attempt}); merging again")
    raise RuntimeError("update.json kept being overwritten by other jobs")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--tag", required=True)
    parser.add_argument("--dist", required=True, help="folder with this job's release files")
    parser.add_argument("--repo", required=True, help="owner/name on GitHub")
    parser.add_argument("--notes-file", default=None)
    parser.add_argument("--key", default=os.environ.get("UPDATE_SIGNING_KEY_FILE"), help="PEM private key to sign update.json with")
    args = parser.parse_args()

    if not re.match(r"^v\d+\.\d+\.\d+(-preview\.\d+)?$", args.tag):
        print(f"not a release tag: {args.tag}", file=sys.stderr)
        return 2
    files = sorted(os.path.join(args.dist, n) for n in os.listdir(args.dist)
                   if os.path.isfile(os.path.join(args.dist, n)) and n not in (MANIFEST, SIGNATURE))
    if not files:
        print(f"no files in {args.dist}", file=sys.stderr)
        return 1

    ensure_release(args.tag, args.repo, args.notes_file)
    upload(args.tag, args.repo, files)
    if args.key:
        merge_manifest(args.tag, args.repo, args.dist, args.key)
    else:
        print("::warning::UPDATE_SIGNING_KEY is not set: no update manifest, so installed copies will not update to this release.")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as exc:
        print(f"{' '.join(map(str, exc.cmd))} failed: {exc.stderr or exc.stdout or exc.returncode}", file=sys.stderr)
        sys.exit(1)
