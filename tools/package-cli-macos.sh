#!/usr/bin/env bash
# Publishes, signs, and packages Octopus CLI for macOS (osx-arm64 or osx-x64).
#
#   tools/package-cli-macos.sh <rid> <version> <dist-dir>
set -euo pipefail

RID="${1:?usage: package-cli-macos.sh <osx-arm64|osx-x64> <version> <dist-dir>}"
VERSION="${2:?usage: package-cli-macos.sh <osx-arm64|osx-x64> <version> <dist-dir>}"
DIST="${3:?usage: package-cli-macos.sh <osx-arm64|osx-x64> <version> <dist-dir>}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

PUB_DIR="$(mktemp -d "${TMPDIR:-/tmp}/octopus-cli-pub.XXXXXX")"
STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/octopus-cli-stage.XXXXXX")"
trap 'rm -rf "$PUB_DIR" "$STAGE_DIR"' EXIT

dotnet publish src/Octopus.Cli/Octopus.Cli.csproj -c Release -r "$RID" \
  -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false \
  -o "$PUB_DIR"

cp "$PUB_DIR/octopus" "$STAGE_DIR/octopus"
chmod 755 "$STAGE_DIR/octopus"
if [ -f "$PUB_DIR/minipty_spawn_helper" ]; then
  cp "$PUB_DIR/minipty_spawn_helper" "$STAGE_DIR/minipty_spawn_helper"
  chmod 755 "$STAGE_DIR/minipty_spawn_helper"
fi

if [ -n "${SIGN_IDENTITY:-}" ]; then
  for bin in "$STAGE_DIR/octopus" "$STAGE_DIR/minipty_spawn_helper"; do
    if [ -f "$bin" ]; then
      codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$bin"
    fi
  done
  if [ "${NOTARIZE:-0}" = "1" ] && [ -n "${APPLE_ID:-}" ] && [ -n "${APPLE_TEAM_ID:-}" ] && [ -n "${APPLE_APP_SPECIFIC_PASSWORD:-}" ]; then
    NOTARY_ZIP="$PUB_DIR/notary.zip"
    ditto -c -k --keepParent "$STAGE_DIR" "$NOTARY_ZIP"
    xcrun notarytool submit "$NOTARY_ZIP" \
      --apple-id "$APPLE_ID" \
      --team-id "$APPLE_TEAM_ID" \
      --password "$APPLE_APP_SPECIFIC_PASSWORD" \
      --wait
  fi
else
  for bin in "$STAGE_DIR/octopus" "$STAGE_DIR/minipty_spawn_helper"; do
    if [ -f "$bin" ]; then
      codesign --force --sign - "$bin"
    fi
  done
fi

mkdir -p "$DIST"
ARCHIVE="$DIST/Octopus-Cli-${VERSION}-${RID}.tar.gz"
tar -C "$STAGE_DIR" -cf - . | gzip -9 -n > "$ARCHIVE"
ls -lh "$ARCHIVE"
