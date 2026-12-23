# `libghostty-vt.so` for HarmonyOS (`arm64-v8a` / `aarch64-linux-ohos`)

## Status

**Working and verified on the HarmonyOS API 26 arm64 emulator.**

Staged artifact (untracked):
- Path: `packaging/ohos/ghostty/dist/libghostty-vt.so`
- Size: `1,939,440` bytes (~1.85 MiB, stripped with OHOS `llvm-strip --strip-unneeded`)
- SHA-256: `c077d53eaeba7d1c73cf9cb826d2b6ac3f8eb6079a84d3ac6166dc8dea2505a5`
- Commit pin: `packaging/ohos/ghostty/dist/ghostty-commit.txt`

## Upstream Source & Required Overlays

`Octopus.Terminal.Avalonia` consumes `libghostty-vt` through the NuGet package **`TKCode.Arc.Terminal` `1.3.3-preview.6`** (`TKCode.Terminal.Core.Interop.GhosttyNative`, 202 `[LibraryImport("ghostty-vt")]` entry points).

Plain upstream Ghostty is **not** ABI-complete for `TKCode.Arc.Terminal` because the managed bindings also P/Invoke three TKCode overlay extensions (`tkcode_ghostty_set_clipboard_read_deferred`, `tkcode_ghostty_clipboard_read_terminator`, `tkcode_ghostty_modify_other_keys_2`) and rely on four behavioral fixes (`O1`–`O6`).

This build pins the exact upstream Ghostty commit and overlay set from `TKCode.Arc` (`native/ghostty/ghostty-upstream.json`):

- **Repository:** `https://github.com/ghostty-org/ghostty.git`
- **Commit:** `b3dc3d794513c11633e7c3347935693957744e83` (`1.3.2-dev`, 2026-10-15)
- **Zig toolchain:** `0.16.0` (exact version required by this Ghostty commit; Homebrew's `0.17.0` is intentionally skipped)
- **Overlay patches** (vendored under `packaging/ohos/ghostty/overlays/`):
  1. `0001-modes-win32-input-and-disable-paste-events.patch` (`O1`, `O2`)
  2. `0002-tkcode-extensions-clipboard-deferred-and-mok2.patch` (`O3`, `O4`)
  3. `0003-mark-row-dirty-on-metadata-change.patch` (`O5`)
  4. `0004-mark-row-dirty-on-zero-width-grapheme-append.patch` (`O6`)

## Toolchain Findings: `aarch64-linux-musl` vs `aarch64-linux-ohos`

1. **Direct `-Dtarget=aarch64-linux-ohos` fails under Zig 0.16.0 without a custom `--libc` file:**
   Zig 0.16.0 knows the `ohos` ABI tag, but does not bundle OpenHarmony libc headers. Building `pkg/simdutf/vendor/simdutf.cpp` fails with missing `<stdlib.h>` / `<strings.h>`.
2. **`-Dtarget=aarch64-linux-musl` builds cleanly out of the box — and needs no binary patching:**
   - Zig 0.16.0 bundles full musl headers and a dynamic musl stub whose `SONAME` is already **`libc.so`** (not `libc.musl-aarch64.so.1`).
   - Consequently, `zig build -Demit-lib-vt -Dtarget=aarch64-linux-musl -Doptimize=ReleaseFast` emits an AArch64 ELF shared library with:
     - **Single `DT_NEEDED`:** `[libc.so]` (no `libc.musl-aarch64.so.1`, no `libc.so.6`, no `libm.so.6`, no `librt.so.1`, no `libstdc++.so`).
     - **Zero glibc symbol versions.**
     - **64 KiB `LOAD` segment alignment** and non-executable `GNU_STACK (RW)`.
     - **NEON SIMD enabled** (`ghostty_build_info(SIMD) == true` via `highway` + `simdutf`).
   - `build-ghostty-vt.sh` still inspects `DT_NEEDED` with `llvm-readelf`, includes an automatic `.dynstr` patcher (`libc.musl-aarch64.so.1` → `libc.so`, same technique as `packaging/ohos/scripts/prep_graphics.py`) in case a future Zig release changes musl's stub SONAME, and fails if final `DT_NEEDED != ['libc.so']`.

## Verification Results

### 1. Static ELF & Symbol Verification (`llvm-readelf`)

Verified with `/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native/llvm/bin/llvm-readelf`:

- **ELF Header:** `ELF64`, 2's complement little endian, `Type: DYN`, `Machine: AArch64`
- **Dynamic Section:**
  - `DT_NEEDED`: `[libc.so]` only
  - `DT_SONAME`: `[libghostty-vt.so.0]` (matches NuGet `linux-arm64` and `android-arm64` builds)
  - `DT_FLAGS`: `BIND_NOW` (`FLAGS_1: NOW`)
- **Exported API symbols:** `208` (`ghostty_*` + `tkcode_ghostty_*`) — **0 differences** compared to `TKCode.Arc.Terminal 1.3.3-preview.6` `runtimes/linux-arm64/native/libghostty-vt.so` and `runtimes/android-arm64/native/libghostty-vt.so`. All `202` managed `[LibraryImport("ghostty-vt")]` entry points are present.
- **Undefined symbols:** `32` standard C/POSIX/math functions (`getenv`, `strlen`, `bcmp`, `memcpy`, `memmove`, `calloc`, `write`, `__errno_location`, `madvise`, `sysconf`, `munmap`, `shm_open`, `shm_unlink`, `mmap`, `log`, `exp`, `logf`, `expf`, `readlink`, `lseek`, `preadv`, `close`, `unlinkat`, `openat`, `realpath`, `readv`, `mremap`, `malloc`, `posix_memalign`, `free`, `malloc_usable_size`, `realloc`) — **all 32/32 verified present** in HarmonyOS native SDK `sysroot/usr/lib/aarch64-linux-ohos/libc.so`.

### 2. Live Runtime Probe on HarmonyOS Emulator (API 26, `arm64-v8a`)

Compiled a standalone `aarch64-linux-ohos` probe binary with OHOS SDK `clang`, pushed it with `dist/libghostty-vt.so` to `/data/local/tmp/ghostty-vt-verify/` via `hdc`, executed under the emulator's dynamic loader, and cleaned up `/data/local/tmp/ghostty-vt-verify/`:

```text
dlopen(/data/local/tmp/ghostty-vt-verify/libghostty-vt.so, RTLD_NOW): OK
version: 0.1.0-dev | simd: true
type_json len: 49236
O1 win32-input-mode 9001: true
O4 modifyOtherKeys2 after CSI >4;2m: true
O3 clipboard_read_requests=1 terminator=1 (expect 1=BEL)
OHOS RUNTIME PROBE PASSED!
```

## Reproducing the Build

```bash
./packaging/ohos/ghostty/build-ghostty-vt.sh
```

What the script does:
1. Locates Zig `0.16.0` (checking `$GHOSTTY_ZIG`, `$TKCODE_ZIG`, `~/.cache/tkcode/zig/0.16.0/zig`, `PATH`) or downloads and SHA-256-verifies the official `ziglang.org` archive into `~/.cache/tkcode/zig/0.16.0/`.
2. Shallow-fetches Ghostty commit `b3dc3d794513c11633e7c3347935693957744e83` into `/tmp/ghostty-ohos-build/ghostty-b3dc3d794513` (override with `--work` or `GHOSTTY_WORK_DIR`).
3. Applies the four overlay patches from `packaging/ohos/ghostty/overlays/`.
4. Runs `zig build -Demit-lib-vt -Dtarget=aarch64-linux-musl -Doptimize=ReleaseFast` (cold build ~9–10 min; warm cache ~3–5 s; shares `ZIG_GLOBAL_CACHE_DIR` defaulting to `~/.cache/tkcode/zig-global`).
5. Strips with OHOS `llvm-strip --strip-unneeded` (keeping the unstripped `.debug` copy in the `/tmp` work directory).
6. Runs `llvm-readelf` validation (AArch64 DYN, `DT_NEEDED == ['libc.so']`, required `ghostty_*` / `tkcode_ghostty_*` exports, and OHOS sysroot `libc.so` symbol cross-check).
7. Writes `dist/libghostty-vt.so`, `dist/libghostty-vt.so.sha256`, and `dist/ghostty-commit.txt`.

## License Implications

All code linked into `libghostty-vt.so` is under permissive open-source licenses (no GPL/LGPL/copyleft):

| Component | Upstream | License |
|---|---|---|
| Ghostty (`libghostty-vt`) | `ghostty-org/ghostty` (`b3dc3d794513`) | MIT |
| TKCode.Arc VT overlays (`O1`–`O6`) | `AIDotNet/TKCode.Arc` | MIT |
| `uucode` (Unicode tables) | `jacobsandlund/uucode` `0.2.0` | MIT |
| `highway` (SIMD primitives) | `google/highway` `1.2.0` | Apache-2.0 OR BSD-3-Clause |
| `simdutf` (UTF-8 / Base64 SIMD) | `simdutf/simdutf` `5.2.8` | Apache-2.0 OR MIT |
| `wuffs` (image/deflate helpers) | `google/wuffs` | Apache-2.0 OR MIT |
| `pixels` (color helpers) | `wuffs` dep | CC0-1.0 |
| `zlib` (if referenced) | `madler/zlib` | zlib License |

**Shipping obligation:** Preserve the copyright notices and MIT/Apache-2.0/BSD-3-Clause license texts in the app's third-party notices when distributing the HarmonyOS HAP.

## Remaining Integration Steps (For HAP Integrator)

1. **Stage into the HAP:** Copy `packaging/ohos/ghostty/dist/libghostty-vt.so` into `entry/libs/arm64-v8a/libghostty-vt.so` during HAP staging (e.g., in `build-ohos.sh`).
2. **Do NOT ship NuGet's `publish/libghostty-vt.so`:** Because `TKCode.Arc.Terminal` currently ships `linux-arm64` (glibc) rather than `linux-musl-arm64`, `dotnet publish -r linux-musl-arm64` may copy the glibc `libghostty-vt.so` (which links `libc.so.6`, `libm.so.6`, `librt.so.1`) into the publish output. Always overwrite/replace it with `packaging/ohos/ghostty/dist/libghostty-vt.so` when populating `entry/libs/arm64-v8a/`.
3. **Managed `dlopen` resolution:** `TKCode.Terminal.Core.Interop.GhosttyLibrary` imports `"ghostty-vt"`, which .NET on Linux/OHOS resolves via `dlopen("libghostty-vt.so", ...)` from `entry/libs/arm64-v8a/` without needing any custom `DllImportResolver` change.
4. **Git ignore / binary policy:** `packaging/ohos/ghostty/dist/` is currently untracked. Decide in `packaging/ohos/.gitignore` whether `ghostty/dist/` should be ignored like `prebuilt/` and `runtime-native/` (and regenerated via `build-ghostty-vt.sh` or fetched by hash).
5. **Upgrading `TKCode.Arc.Terminal` later:** Whenever `ArcVersion` in `Directory.Packages.props` bumps to a version with a newer Ghostty commit or overlays, sync `packaging/ohos/ghostty/ghostty-upstream.json` and `packaging/ohos/ghostty/overlays/` from `TKCode.Arc` (`native/ghostty/`) and re-run `build-ghostty-vt.sh`.
