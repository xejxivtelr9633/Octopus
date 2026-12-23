#!/usr/bin/env bash
# Publishes Octopus CLI (NativeAOT Size; linux-x64 by default, or OCTOPUS_LINUX_RID=linux-arm64) inside an
# AlmaLinux 8 (glibc 2.28) container and writes Octopus-Cli-<version>-<rid>.tar.gz into <dist-dir>.
#
#   OCTOPUS_LINUX_RID=linux-x64 tools/publish-cli-linux.sh <version> <dist-dir>
set -euo pipefail

VERSION="${1:?usage: publish-cli-linux.sh <version> <dist-dir>}"
DIST="${2:?usage: publish-cli-linux.sh <version> <dist-dir>}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
IMAGE="${OCTOPUS_LINUX_BUILD_IMAGE:-almalinux:8}"
RID="${OCTOPUS_LINUX_RID:-linux-x64}"
MAX_GLIBC="${OCTOPUS_MAX_GLIBC:-2.28}"
MAX_GLIBCXX="${OCTOPUS_MAX_GLIBCXX:-3.4.25}"

mkdir -p "$DIST"
DIST="$(cd "$DIST" && pwd)"

case "$RID" in
  linux-x64) DOCKER_PLATFORM=linux/amd64 ;;
  linux-arm64) DOCKER_PLATFORM=linux/arm64 ;;
  *) echo "error: unsupported OCTOPUS_LINUX_RID: $RID (expected linux-x64 or linux-arm64)" >&2; exit 2 ;;
esac
DOCKER_PLATFORM="${OCTOPUS_LINUX_PLATFORM:-$DOCKER_PLATFORM}"

HOST_UID="$(id -u)"
HOST_GID="$(id -g)"

docker run --rm -i --platform "$DOCKER_PLATFORM" \
  -v "$ROOT:/src:ro" \
  -v "$DIST:/dist" \
  -e "VERSION=$VERSION" \
  -e "RID=$RID" \
  -e "MAX_GLIBC=$MAX_GLIBC" \
  -e "MAX_GLIBCXX=$MAX_GLIBCXX" \
  -e "HOST_UID=$HOST_UID" \
  -e "HOST_GID=$HOST_GID" \
  -e "DOTNET_NOLOGO=true" \
  -e "DOTNET_CLI_TELEMETRY_OPTOUT=true" \
  -e "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=true" \
  "$IMAGE" \
  bash -s <<'CONTAINER_EOF'
set -euo pipefail

dnf install -y --setopt=install_weak_deps=False gcc zlib-devel libicu

mkdir -p /work
tar -C /src \
  --exclude=./.git \
  --exclude=./build \
  --exclude=./dist \
  --exclude=./images \
  --exclude=./design \
  --exclude='*/bin' \
  --exclude='*/obj' \
  -cf - . | tar -C /work -xf -

cd /work

SDK_VERSION="$(sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' /work/global.json | head -n 1)"
[ -n "$SDK_VERSION" ] || { echo "error: could not read sdk.version from global.json" >&2; exit 1; }

curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version "$SDK_VERSION" --install-dir /opt/dotnet --no-path
export DOTNET_ROOT=/opt/dotnet
export PATH="/opt/dotnet:$PATH"
export CppCompilerAndLinker=gcc

rm -rf /tmp/publish /tmp/stage
dotnet publish src/Octopus.Cli/Octopus.Cli.csproj -c Release -r "$RID" \
  -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false \
  -o /tmp/publish

mkdir -p /tmp/stage
cp /tmp/publish/octopus /tmp/stage/octopus
chmod 755 /tmp/stage/octopus
if [ -f /tmp/publish/minipty_spawn_helper ]; then
  cp /tmp/publish/minipty_spawn_helper /tmp/stage/minipty_spawn_helper
  chmod 755 /tmp/stage/minipty_spawn_helper
fi

bash /work/tools/check-linux-glibc.sh /tmp/stage "$MAX_GLIBC" "$MAX_GLIBCXX"

ldd_out="$(ldd /tmp/stage/octopus 2>&1 || true)"
if printf '%s\n' "$ldd_out" | grep -qE "version \`GLIBC_|version \`GLIBCXX_"; then
  echo "ERROR: dynamic loader version mismatch for octopus:" >&2
  printf '%s\n' "$ldd_out" >&2
  exit 1
fi

ARCHIVE="/dist/Octopus-Cli-${VERSION}-${RID}.tar.gz"
tar -C /tmp/stage -cf - . | gzip -9 -n > "$ARCHIVE"
chown "$HOST_UID:$HOST_GID" "$ARCHIVE"
CONTAINER_EOF

test -f "$DIST/Octopus-Cli-${VERSION}-${RID}.tar.gz"
