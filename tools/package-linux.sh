#!/usr/bin/env bash
# Builds the self-extracting installer Octopus-<version>-linux-<arch>.run (asks for the install directory).
#
#   tools/package-linux.sh <version> <publish-dir> <out-dir> [linux-x64|linux-arm64]
#
# <publish-dir> is the self-contained publish output of src/Octopus.App for that runtime.
set -euo pipefail

VERSION="${1:?usage: package-linux.sh <version> <publish-dir> <out-dir> [linux-x64|linux-arm64]}"
PUBLISH="${2:?usage: package-linux.sh <version> <publish-dir> <out-dir> [linux-x64|linux-arm64]}"
OUT="${3:?usage: package-linux.sh <version> <publish-dir> <out-dir> [linux-x64|linux-arm64]}"
RID="${4:-linux-x64}"

case "$RID" in
  linux-x64|linux-arm64) ;;
  *) echo "error: unsupported Linux runtime: $RID (expected linux-x64 or linux-arm64)" >&2; exit 2 ;;
esac

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

mkdir -p "$WORK/payload"
cp -R "$PUBLISH/." "$WORK/payload/"
find "$WORK/payload" -type f \( -name '*.dbg' -o -name '*.pdb' -o -name '*.xml' -o -name '*.a' \) -delete
if command -v strip >/dev/null 2>&1 && strip --version 2>/dev/null | grep -qi 'GNU'; then
  find "$WORK/payload" -type f -name '*.so' -exec strip --strip-unneeded {} +
fi
cp "$ROOT/src/Octopus.App/Assets/Icon/octopus.png" "$WORK/payload/octopus.png"
cp "$ROOT/packaging/linux/uninstall.sh" "$WORK/payload/uninstall.sh"
chmod +x "$WORK/payload/Octopus" "$WORK/payload/uninstall.sh"
XZ_OPT="-6 -T0" tar -C "$WORK/payload" -cJf "$WORK/payload.tar.xz" .

RUN="$OUT/Octopus-$VERSION-$RID.run"
sed -e "s|@VERSION@|$VERSION|g" -e "s|@RID@|$RID|g" "$ROOT/packaging/linux/install-header.sh" > "$RUN"
cat "$WORK/payload.tar.xz" >> "$RUN"
chmod +x "$RUN"
echo "==> $RUN"
