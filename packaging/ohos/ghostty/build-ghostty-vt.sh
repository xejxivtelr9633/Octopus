#!/usr/bin/env bash
# Reproducible HarmonyOS (arm64-v8a / aarch64-linux-ohos) cross-build of libghostty-vt.so.
#
# Builds the exact upstream Ghostty commit + TKCode.Arc overlays (O1-O6) required by
# TKCode.Arc.Terminal 1.3.3-preview.6, targeting aarch64-linux-musl via Zig 0.16.0.
# Zig's bundled musl dynamic stub links against DT_NEEDED `libc.so` directly (no
# `libc.musl-aarch64.so.1` dependency), which matches HarmonyOS's musl `libc.so` ABI.
# If a future Zig toolchain ever emits `libc.musl-aarch64.so.1`, this script patches
# `.dynstr` in-place (same technique as packaging/ohos/scripts/prep_graphics.py) and
# verifies the final ELF with llvm-readelf.
#
# Usage:
#   ./packaging/ohos/ghostty/build-ghostty-vt.sh [--optimize ReleaseFast|ReleaseSafe] [--out <dir>] [--work <dir>]
#
# Environment overrides:
#   GHOSTTY_ZIG / TKCODE_ZIG   Path to a zig 0.16.0 binary (skips download if version matches)
#   ZIG_GLOBAL_CACHE_DIR       Shared Zig package cache (default: ~/.cache/tkcode/zig-global)
#   OHOS_NATIVE_ROOT           HarmonyOS native SDK root (for llvm-strip, llvm-readelf, sysroot libc.so check)
#   GHOSTTY_WORK_DIR           Scratch directory for Ghostty git checkout & build prefix (default: /tmp/ghostty-ohos-build)

set -euo pipefail

script_dir="$(cd "$(dirname "$0")" && pwd)"
manifest="$script_dir/ghostty-upstream.json"
out_dir="$script_dir/dist"
work_dir="${GHOSTTY_WORK_DIR:-/tmp/ghostty-ohos-build}"
ohos_native_root="${OHOS_NATIVE_ROOT:-/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native}"
optimize=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --optimize) optimize="$2"; shift 2 ;;
    --out)      out_dir="$2"; shift 2 ;;
    --work)     work_dir="$2"; shift 2 ;;
    -h|--help)
      sed -n '2,20p' "$0"
      exit 0
      ;;
    *)
      echo "ERROR: unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

read_manifest() {
  python3 - "$manifest" "$1" <<'PY'
import json, sys
d = json.load(open(sys.argv[1], encoding="utf-8"))
expr = sys.argv[2]
print(eval(expr, {"d": d}))
PY
}

repo="$(read_manifest 'd["repo"]')"
commit="$(read_manifest 'd["commit"]')"
target="$(read_manifest 'd["build"]["target"]')"
optimize="${optimize:-$(read_manifest 'd["build"]["optimize"]')}"
zig_version="$(read_manifest 'd["zig"]["version"]')"
build_args="$(read_manifest '" ".join(d["build"]["args"])')"

# 1. Resolve or install exact Zig version (0.16.0; Ghostty's build.zig requires 0.16.0).
resolve_zig() {
  local cand
  for cand in "${GHOSTTY_ZIG:-}" "${TKCODE_ZIG:-}" "${XDG_CACHE_HOME:-$HOME/.cache}/tkcode/zig/$zig_version/zig" "$(command -v zig 2>/dev/null || true)"; do
    if [[ -n "$cand" && -x "$cand" ]]; then
      if [[ "$("$cand" version 2>/dev/null || true)" == "$zig_version" ]]; then
        echo "$cand"
        return 0
      fi
    fi
  done

  local info base file sha dest tmp actual
  info="$(python3 - "$manifest" <<'PY'
import json, platform, sys
z = json.load(open(sys.argv[1], encoding="utf-8"))["zig"]
arch = {"arm64": "aarch64", "aarch64": "aarch64", "x86_64": "x86_64"}[platform.machine()]
os_ = {"Darwin": "macos", "Linux": "linux"}[platform.system()]
a = z["archives"][f"{arch}-{os_}"]
print(z["baseUrl"], a["file"], a["sha256"])
PY
)"
  read -r base file sha <<< "$info"
  dest="${XDG_CACHE_HOME:-$HOME/.cache}/tkcode/zig/$zig_version"
  echo "Installing Zig $zig_version into $dest ..." >&2
  tmp="$(mktemp -d)"
  trap 'rm -rf "$tmp"' RETURN
  curl -fsSL "${base}${file}" -o "$tmp/$file"
  actual="$(shasum -a 256 "$tmp/$file" | awk '{print $1}')"
  if [[ "$actual" != "$sha" ]]; then
    echo "ERROR: Zig $zig_version SHA-256 mismatch: got $actual, expected $sha" >&2
    exit 1
  fi
  mkdir -p "$dest"
  tar -xJf "$tmp/$file" -C "$dest" --strip-components=1
  echo "$dest/zig"
}

zig="$(resolve_zig)"
export ZIG_GLOBAL_CACHE_DIR="${ZIG_GLOBAL_CACHE_DIR:-$HOME/.cache/tkcode/zig-global}"
echo "Using Zig $("$zig" version): $zig"
echo "Zig global cache: $ZIG_GLOBAL_CACHE_DIR"

# 2. Fetch pinned Ghostty commit into scratch work directory and reset cleanly.
mkdir -p "$work_dir"
src="$work_dir/ghostty-${commit:0:12}"
if [[ ! -d "$src/.git" ]]; then
  git init -q "$src"
  git -C "$src" remote add origin "$repo"
fi
if ! git -C "$src" cat-file -e "$commit^{commit}" 2>/dev/null; then
  echo "Fetching Ghostty commit $commit ..."
  git -C "$src" fetch --depth 1 origin "$commit"
fi
git -C "$src" checkout -q --force "$commit"
git -C "$src" clean -qfd -e zig-pkg -e .zig-cache
if [[ "$(git -C "$src" rev-parse HEAD)" != "$commit" ]]; then
  echo "ERROR: checked-out commit does not match pinned $commit" >&2
  exit 1
fi

# 3. Apply TKCode.Arc overlay patches (O1-O6) in manifest order.
python3 - "$manifest" <<'PY' | while IFS= read -r patch; do
import json, sys
for o in json.load(open(sys.argv[1], encoding="utf-8"))["overlays"]:
    print(o["file"])
PY
  git -C "$src" apply --check "$script_dir/$patch"
  git -C "$src" apply "$script_dir/$patch"
  echo "Applied $patch"
done

# 4. Cross-compile libghostty-vt for aarch64-linux-musl.
prefix="$work_dir/out-$target"
rm -rf "$prefix"
echo "Building: $zig build $build_args -Dtarget=$target -Doptimize=$optimize --prefix $prefix"
# shellcheck disable=SC2086
(cd "$src" && "$zig" build $build_args -Dtarget="$target" -Doptimize="$optimize" --prefix "$prefix")

built_so="$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$prefix/lib/libghostty-vt.so")"
if [[ ! -f "$built_so" ]]; then
  echo "ERROR: expected output not found at $prefix/lib/libghostty-vt.so" >&2
  exit 1
fi

# 5. Stage and strip (keeping unstripped debug copy in work_dir).
mkdir -p "$out_dir"
cp "$built_so" "$work_dir/libghostty-vt.so.debug"
staged_so="$out_dir/libghostty-vt.so"
cp "$built_so" "$staged_so"

strip_tool=""
for c in "$ohos_native_root/llvm/bin/llvm-strip" "$(command -v llvm-strip 2>/dev/null || true)" /opt/homebrew/opt/llvm/bin/llvm-strip; do
  if [[ -n "$c" && -x "$c" ]]; then
    strip_tool="$c"
    break
  fi
done
if [[ -n "$strip_tool" ]]; then
  "$strip_tool" --strip-unneeded "$staged_so"
  echo "Stripped with $strip_tool"
else
  echo "WARNING: llvm-strip not found; leaving libghostty-vt.so unstripped" >&2
fi

# 6. Verify ELF architecture, DT_NEEDED (patching libc.musl-aarch64.so.1 -> libc.so if ever present),
#    required exported ABI symbols, and undefined symbol coverage against OHOS sysroot libc.so.
readelf_tool=""
for c in "$ohos_native_root/llvm/bin/llvm-readelf" "$(command -v llvm-readelf 2>/dev/null || true)" /opt/homebrew/opt/llvm/bin/llvm-readelf; do
  if [[ -n "$c" && -x "$c" ]]; then
    readelf_tool="$c"
    break
  fi
done
if [[ -z "$readelf_tool" ]]; then
  echo "ERROR: llvm-readelf not found (set OHOS_NATIVE_ROOT or install LLVM)" >&2
  exit 1
fi

ohos_libc="$ohos_native_root/sysroot/usr/lib/aarch64-linux-ohos/libc.so"

python3 - "$readelf_tool" "$staged_so" "$ohos_libc" <<'PY'
import re
import subprocess
import sys
from pathlib import Path

readelf, so_str, ohos_libc_str = sys.argv[1:4]
so_path = Path(so_str)
ohos_libc = Path(ohos_libc_str)

def run_readelf(*args: str) -> str:
    return subprocess.check_output([readelf, *args, str(so_path)], text=True)

def needed_libs() -> list[str]:
    return re.findall(r"\(NEEDED\)\s+Shared library:\s+\[([^\]]+)\]", run_readelf("-d"))

# Verify ELF header
hdr = run_readelf("-h")
assert "Class:                             ELF64" in hdr, f"Not ELF64:\n{hdr}"
assert "Type:                              DYN" in hdr, f"Not DYN shared object:\n{hdr}"
assert "Machine:                           AArch64" in hdr, f"Not AArch64:\n{hdr}"

# Patch libc.musl-aarch64.so.1 -> libc.so ONLY if present (Zig 0.16.0 already emits libc.so directly).
needed = needed_libs()
if "libc.musl-aarch64.so.1" in needed:
    sec_out = run_readelf("--section-headers", "--wide")
    m = re.search(r"\.dynstr\s+STRTAB\s+[0-9a-f]+\s+([0-9a-f]+)\s+([0-9a-f]+)", sec_out)
    if not m:
        raise SystemExit("ERROR: .dynstr section not found")
    off, length = int(m.group(1), 16), int(m.group(2), 16)
    data = bytearray(so_path.read_bytes())
    table = bytes(data[off : off + length])
    needle = b"libc.musl-aarch64.so.1\0"
    idx = table.find(needle)
    if idx < 0 or table.find(needle, idx + 1) >= 0:
        raise SystemExit("ERROR: expected unique libc.musl-aarch64.so.1 in .dynstr")
    pos = off + idx
    data[pos : pos + len(needle)] = b"\0" * len(needle)
    data[pos : pos + 7] = b"libc.so"
    so_path.write_bytes(bytes(data))
    print("Patched DT_NEEDED libc.musl-aarch64.so.1 -> libc.so")
    needed = needed_libs()

assert "libc.musl-aarch64.so.1" not in needed, f"Forbidden musl loader in DT_NEEDED: {needed}"
assert needed == ["libc.so"], f"Unexpected DT_NEEDED entries (expected ['libc.so']): {needed}"

# Verify dynamic symbols
def parse_dyn_syms(path: Path) -> tuple[set[str], set[str]]:
    out = subprocess.check_output([readelf, "--dyn-syms", "--wide", str(path)], text=True)
    defined, undef = set(), set()
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 8 and parts[0].endswith(":"):
            ndx = parts[6]
            name = parts[7].split("@")[0]
            if not name:
                continue
            if ndx == "UND":
                undef.add(name)
            else:
                defined.add(name)
    return defined, undef

so_def, so_und = parse_dyn_syms(so_path)
required_spot = [
    "ghostty_build_info",
    "ghostty_type_json",
    "ghostty_terminal_new",
    "ghostty_terminal_free",
    "ghostty_terminal_vt_write",
    "tkcode_ghostty_set_clipboard_read_deferred",
    "tkcode_ghostty_clipboard_read_terminator",
    "tkcode_ghostty_modify_other_keys_2",
]
missing_spot = [s for s in required_spot if s not in so_def]
assert not missing_spot, f"Missing required exported symbols: {missing_spot}"

api_count = sum(1 for s in so_def if s.startswith("ghostty_") or s.startswith("tkcode_ghostty_"))
print(f"Verified ELF: AArch64 DYN, DT_NEEDED={needed}, exported API symbols={api_count}, UND={len(so_und)}")

if ohos_libc.is_file():
    libc_def, _ = parse_dyn_syms(ohos_libc)
    missing_imp = sorted(s for s in so_und if s not in libc_def)
    assert not missing_imp, f"Undefined symbols missing from OHOS sysroot libc.so: {missing_imp}"
    print(f"Verified all {len(so_und)} undefined symbols resolve against OHOS sysroot libc.so")
else:
    print(f"Note: OHOS sysroot libc.so not found at {ohos_libc}; skipped sysroot symbol cross-check")
PY

# 7. Write commit pin and SHA-256 manifest alongside staged .so.
printf '%s\n' "$commit" > "$out_dir/ghostty-commit.txt"
(cd "$out_dir" && shasum -a 256 libghostty-vt.so > libghostty-vt.so.sha256)
ls -lh "$out_dir"
cat "$out_dir/libghostty-vt.so.sha256"
