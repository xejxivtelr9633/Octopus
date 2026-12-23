#!/usr/bin/env bash
# Builds Octopus.app + a .dmg for one macOS runtime id from a self-contained publish, and a .zip of the same app for
# automatic updates (design/10-自动更新.md §5.3).
#
#   tools/package-macos.sh <rid: osx-arm64|osx-x64> <version> <out-dir>
#
# Environment:
#   SIGN_IDENTITY   codesign identity (a Developer ID Application hash/name). "-" or unset = ad-hoc signature.
#   NOTARIZE=1      notarize + staple the app and the dmg (needs a real SIGN_IDENTITY and the three variables below).
#   APPLE_ID, APPLE_TEAM_ID, APPLE_APP_SPECIFIC_PASSWORD
#   BUNDLE_ID       default com.aidotnet.octopus
set -euo pipefail

RID="${1:?usage: package-macos.sh <rid> <version> <out-dir>}"
VERSION="${2:?usage: package-macos.sh <rid> <version> <out-dir>}"
OUT="${3:?usage: package-macos.sh <rid> <version> <out-dir>}"
SIGN_IDENTITY="${SIGN_IDENTITY:--}"
BUNDLE_ID="${BUNDLE_ID:-com.aidotnet.octopus}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

# CFBundleVersion must be dotted numbers: drop any -prerelease / +build suffix.
NUMERIC_VERSION="${VERSION%%[-+]*}"

echo "==> publish ($RID)"
# A Release publish for a runtime is NativeAOT (Octopus.App.csproj): one native executable, no managed .dll files that
# would count as unsigned nested code in Contents/MacOS; the native libraries stay beside it as real Mach-O files.
dotnet publish "$ROOT/src/Octopus.App" -c Release -r "$RID" \
  -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$WORK/publish"
# The stripped symbols (Octopus.dSYM), project PDBs, XML docs and link-time static archives are not shipped.
find "$WORK/publish" -type d -name '*.dSYM' -prune -exec rm -rf {} +
find "$WORK/publish" -type f \( -name '*.pdb' -o -name '*.dbg' -o -name '*.xml' -o -name '*.a' \) -delete

echo "==> assemble Octopus.app"
APP="$WORK/Octopus.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$WORK/publish/." "$APP/Contents/MacOS/"
# Static archives are link-time leftovers: not needed at run time, and not signable.
find "$APP" -name '*.a' -delete
# Package license/notice files (e.g. Jaunt.THIRD_PARTY_NOTICES.md) land beside the executable; codesign treats any
# non-Mach-O file in Contents/MacOS as an unsigned subcomponent and refuses to seal the bundle, so keep them in Resources.
mkdir -p "$APP/Contents/Resources/Notices"
find "$APP/Contents/MacOS" -maxdepth 1 -type f \( -name '*.md' -o -name '*.txt' \) -exec mv {} "$APP/Contents/Resources/Notices/" \;
# The built-in plugin packages and authoring skills are data (JS + manifests + docs), not code: same reason. The app looks for them here (PluginsAppModule).
if [ -d "$APP/Contents/MacOS/BuiltinPlugins" ]; then mv "$APP/Contents/MacOS/BuiltinPlugins" "$APP/Contents/Resources/BuiltinPlugins"; fi
if [ -d "$APP/Contents/MacOS/BuiltinSkills" ]; then mv "$APP/Contents/MacOS/BuiltinSkills" "$APP/Contents/Resources/BuiltinSkills"; fi
cp "$ROOT/src/Octopus.App/Assets/Icon/octopus.icns" "$APP/Contents/Resources/octopus.icns"
sed -e "s|@BUNDLE_ID@|$BUNDLE_ID|g" -e "s|@VERSION@|$NUMERIC_VERSION|g" \
  "$ROOT/packaging/macos/Info.plist" > "$APP/Contents/Info.plist"
chmod +x "$APP/Contents/MacOS/Octopus"

# Guard macOS 13 compatibility across all bundled executables (Octopus, octopus-signal, ...):
# - libunwind::findDynamicUnwindSections is absent from macOS 13's libSystem.B.dylib (see Directory.Build.targets FixMiniPtyMacOsLinkerOrder).
# - _swift_getTypeByMangledNameInContext2 and _swift_getTypeByMangledNameInContextInMetadataState2 are absent from macOS 13's
#   libswiftCore.dylib (see Directory.Build.targets AddMacOs13SwiftCompatShim).
while IFS= read -r -d '' bin; do
  if file -b "$bin" | grep -q 'Mach-O'; then
    bad_syms="$(nm -u "$bin" | grep -E 'findDynamicUnwindSections|swift_getTypeByMangledNameInContext(InMetadataState)?2$' || true)"
    if [ -n "$bad_syms" ]; then
      echo "error: $(basename "$bin") dynamically imports macOS 14+ symbol(s) (breaks macOS 13 launch):" >&2
      echo "$bad_syms" >&2
      exit 1
    fi
  fi
done < <(find "$APP/Contents/MacOS" -maxdepth 1 -type f -print0)

# Strip debug and local (non-global) symbols from bundled dylibs before codesign; exported symbols stay intact.
while IFS= read -r -d '' dylib; do
  tmp="$WORK/$(basename "$dylib").stripped"
  if strip -S -x -o "$tmp" "$dylib" 2>/dev/null; then
    orig_sz="$(stat -f%z "$dylib")"
    new_sz="$(stat -f%z "$tmp")"
    if [ "$new_sz" -lt "$orig_sz" ]; then
      mv "$tmp" "$dylib"
    else
      rm -f "$tmp"
    fi
  else
    rm -f "$tmp"
  fi
done < <(find "$APP/Contents" -type f -name '*.dylib' -print0)

echo "==> codesign ($([ "$SIGN_IDENTITY" = "-" ] && echo ad-hoc || echo "$SIGN_IDENTITY"))"
if [ "$SIGN_IDENTITY" = "-" ]; then TIMESTAMP=(--timestamp=none); else TIMESTAMP=(--timestamp); fi
# Inner code first (dylibs, createdump, ...), then the bundle itself, which also signs the main executable.
while IFS= read -r -d '' f; do
  if file -b "$f" | grep -q 'Mach-O'; then
    codesign --force --options runtime "${TIMESTAMP[@]}" --sign "$SIGN_IDENTITY" "$f"
  fi
done < <(find "$APP/Contents" -type f ! -path "$APP/Contents/MacOS/Octopus" -print0)
codesign --force --options runtime "${TIMESTAMP[@]}" \
  --entitlements "$ROOT/packaging/macos/entitlements.plist" --sign "$SIGN_IDENTITY" "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"

notarize() { # <file> : submit, wait, fail loudly with Apple's log when not accepted
  local result status id
  result="$(xcrun notarytool submit "$1" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" \
    --password "$APPLE_APP_SPECIFIC_PASSWORD" --wait --output-format json)"
  status="$(plutil -extract status raw -o - - <<<"$result")"
  id="$(plutil -extract id raw -o - - <<<"$result")"
  echo "notarization $id: $status"
  if [ "$status" != "Accepted" ]; then
    xcrun notarytool log "$id" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" \
      --password "$APPLE_APP_SPECIFIC_PASSWORD" || true
    exit 1
  fi
}

if [ "${NOTARIZE:-0}" = "1" ]; then
  [ "$SIGN_IDENTITY" != "-" ] || { echo "NOTARIZE=1 needs a real SIGN_IDENTITY" >&2; exit 1; }
  echo "==> notarize app"
  ditto -c -k --keepParent "$APP" "$WORK/Octopus.zip"
  notarize "$WORK/Octopus.zip"
  xcrun stapler staple "$APP"
fi

# The update package: the final app (notarized and stapled when NOTARIZE=1), zipped so ditto -x restores it exactly.
echo "==> update zip"
ZIP="$OUT/Octopus-$VERSION-$RID.zip"
rm -f "$ZIP"
ditto -c -k --keepParent "$APP" "$ZIP"

echo "==> dmg"
DMG="$OUT/Octopus-$VERSION-$RID.dmg"
STAGE="$WORK/dmg"
mkdir -p "$STAGE"
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
rm -f "$DMG"
# ULMO uses LZMA (supported since macOS 10.15; Octopus targets macOS 13+), ~30% smaller than UDZO.
hdiutil create -volname "Octopus" -srcfolder "$STAGE" -fs HFS+ -format ULMO -ov "$DMG"
if [ "$SIGN_IDENTITY" != "-" ]; then
  codesign --force --timestamp --sign "$SIGN_IDENTITY" "$DMG"
fi
if [ "${NOTARIZE:-0}" = "1" ]; then
  echo "==> notarize dmg"
  notarize "$DMG"
  xcrun stapler staple "$DMG"
  xcrun stapler validate "$DMG"
fi

echo "==> $DMG"
echo "==> $ZIP"
