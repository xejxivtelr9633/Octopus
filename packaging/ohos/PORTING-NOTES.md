# HarmonyOS (OHOS) port of Octopus.Mobile — handoff notes

Everything below was established empirically on 2026-12-05 against a running HarmonyOS emulator.
Do not re-derive it; read this first.

## Goal

Ship the Octopus phone app (`src/Octopus.Mobile`, net11.0, Avalonia 12.2.1) as a HarmonyOS NEXT
HAP running on the arm64 emulator. Architecture:

```
ArkUI XComponent (ArkTS) <-> libavalonia_ohos_bridge.so (C/C++, NDK) <-> dlopen libavalonia_ohos_app.so
                                                                      (the whole .NET app, NativeAOT linux-musl-arm64)
```

- `src/Avalonia.OpenHarmony/` — vendored fork of github.com/maxinglo/Avalonia.OpenHarmony (MIT), currently
  pinned to Avalonia 12.1.6 private APIs and **failing to compile against 12.2.1**. Porting it is task #1.
  It already targets net11.0 in this copy.
- `src/Octopus.Mobile.Ohos/` — the platform head to be created (like `src/Octopus.Mobile.Android` but for OHOS):
  a NativeAOT shared library exporting the `avaoh_*` entry points, starting `MobileApp` through the backend's
  `OpenHarmonyHost`.
- `packaging/ohos/` — HAP template, cross toolchain, graphics/runtime native libs, scripts.

## Proven facts (do not re-verify)

1. **stock .NET 11 runtime works inside the app sandbox on this emulator** (HarmonyOS 7.0.0 API 26, arm64, 2in1).
   The historical seccomp `get_mempolicy` SIGSYS problem (HarmonyOS 5 era) does not occur on API 26:
   a Counter sample built with the stock `Microsoft.NETCore.App.Runtime.linux-musl-arm64` 11.x pack renders
   and handles touch fine. Therefore: keep everything net11.0, do NOT use the .NET 9 vendored OHOS runtime pack.
2. Counter sample (Avalonia 12.1.6 + net11) runs: UI renders (software rendering), taps increment the counter.
3. Plain console executables pushed to `/data/local/tmp` DO run under `hdc shell` on the emulator
   (useful for quick runtime probes, but shell context is not the app sandbox — the Counter test is the truth).

## Environment

- hdc: `/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/toolchains/hdc` (device `127.0.0.1:5555` already connected)
- DevEco root: `/Applications/DevEco-Studio.app/Contents` — SDK at `sdk/default`, native at `sdk/default/openharmony/native`
  (apiVersion 26, platformVersion 26.0.1)
- Java: `/Applications/DevEco-Studio.app/Contents/jbr/Contents/Home`
- node/ohpm/hvigor: `/Applications/DevEco-Studio.app/Contents/tools/{node/bin,ohpm/bin,hvigor/bin}`
- llvm-readelf/clang: `<native>/llvm/bin/`
- Emulator input: `hdc shell uinput -T -c <x> <y>` (physical pixels, screen is 3120x2080)
- Screenshot: `hdc shell snapshot_display -f /data/local/tmp/s.jpeg` then `hdc file recv ...`
- Launch: `hdc shell aa start -b <bundleName> -a EntryAbility`; logs: `hdc shell hilog -x`;
  crash logs: `hdc shell cat /data/log/faultlog/faultlogger/cppcrash-<bundle>-<latest>` — symbolize with
  `<native>/llvm/bin/llvm-addr2line -e libavalonia_ohos_app.so.dbg -f -C <pc-offset>`

## Build pipeline (proven end-to-end)

Managed publish (run from repo root; adjust paths):

```bash
dotnet publish <app.csproj> -c Release -r linux-musl-arm64 -o <out> \
  -p:OpenHarmonyBuild=true -p:OpenHarmonyApiLevel=26 -p:OpenHarmonyAbi=arm64-v8a \
  -p:OpenHarmonySdkRoot=/Applications/DevEco-Studio.app/Contents/sdk/default \
  -p:OpenHarmonyNativeRoot=/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native \
  -m:1 -nr:false
```

The csproj needs (see `src/Avalonia.OpenHarmony` usage):
```
<NativeLib Condition="'$(OpenHarmonyBuild)' == 'true'">Shared</NativeLib>
<PublishAot Condition="'$(OpenHarmonyBuild)' == 'true'">true</PublishAot>
<InvariantGlobalization Condition="'$(OpenHarmonyBuild)' == 'true'">true</InvariantGlobalization>
<Import Project="<repo>/packaging/ohos/toolchain/OpenHarmonyCross.targets" Condition="'$(OpenHarmonyBuild)' == 'true'"/>
```

HAP build:

```bash
export DEVECO_SDK_HOME=/Applications/DevEco-Studio.app/Contents/sdk \
  JAVA_HOME=/Applications/DevEco-Studio.app/Contents/jbr/Contents/Home \
  HVIGOR_USER_HOME=<cache>/hvigor OHPM_HOME=<cache>/ohpm \
  PATH="/Applications/DevEco-Studio.app/Contents/tools/node/bin:/Applications/DevEco-Studio.app/Contents/tools/ohpm/bin:/Applications/DevEco-Studio.app/Contents/tools/hvigor/bin:$JAVA_HOME/bin:$PATH"
cd <staged-hap-dir> && ohpm install --all && hvigorw assembleHap --mode module -p product=default -p module=entry@default -p buildMode=debug --no-daemon
# unsigned HAP at entry/build/default/outputs/default/entry-default-unsigned.hap — installs fine on the emulator
hdc install <hap>
```

## Pitfalls already hit (each cost real time)

1. **`ExcludeAssets="all"` on SkiaSharp.NativeAssets.Linux / HarfBuzzSharp.NativeAssets.Linux prunes the whole
   transitive closure** (Avalonia.Skia/SkiaSharp managed disappear from project.assets.json) → ILC warning
   "Method ... will always throw because: Failed to load assembly 'Avalonia.Skia'" → runtime SIGABRT with
   FileNotFoundException inside OpenHarmonyHost.Run. Fix: do NOT use ExcludeAssets; reference
   `Avalonia.Skia` and `Avalonia.HarfBuzz` DIRECTLY from the app project.
2. **After any csproj or `#if` change: `rm -rf bin obj` (or the artifacts obj dir) before re-publishing** —
   the AOT cache silently goes stale and republish exits 0 without updating the .so.
   Judge by output mtime/symbols, never by exit code.
3. net11 NativeAOT prepends another `lib`: output is `liblibavalonia_ohos_app.so` when AssemblyName is
   `libavalonia_ohos_app`. Either rename when staging or set AssemblyName without the lib prefix for net11.
4. The HAP is installable unsigned on the emulator. Signing is out of scope for now.
5. Graphics libs (libSkiaSharp/libHarfBuzzSharp/freetype/fontconfig/...) come from musl linux builds whose
   DT_NEEDED is `libc.musl-aarch64.so.1`; OHOS has no such soname — they must be binary-patched to `libc.so`.
   Use the proven python port: `python3 packaging/ohos/scripts/prep_graphics.py` (edit paths inside first;
   it verifies SHA-256 of every input against the pinned lock hashes — do not silence mismatches).
   The unpatched copies that NuGet drops into the publish output MUST NOT be shipped.
6. `entry/libs/arm64-v8a/` needs: patched graphics libs (10), `libavalonia_ohos_app.so`, and for anything using
   ICU/SSL: `libicui18n.so.72 libicuuc.so.72 libssl.so.3` from `packaging/ohos/runtime-native/`.
   WARNING: libcrypto.so is NOT in that set (upstream gap) — TLS/`System.Security.Cryptography` will die at
   startup unless a musl libcrypto is added (Alpine aarch64 edge is the suggested source; verify hashes and
   patch like the others). Octopus needs TLS for the relay — this is a known open task, not a blocker for first UI.
7. `System.Net.Security.Native` is removed from linking by the cross targets (no GSS on OHOS) — already handled.
8. Linux arm64 emulator vs x86_64: this emulator is `arm64-v8a` ONLY (`hdc shell param get const.product.cpu.abilist`).

## Known 12.2.1 breakage in the backend (starting point, there may be more)

```
SurfaceTopLevel / OpenHarmonyChildWindow: ITopLevelImpl.Paint signature changed
  (now involves Action<ITopLevelImpl.PaintOptions?>)
OpenHarmonyWindowedSkia: IPlatformRenderInterface.CreateStreamGeometryBuilder(IGeometryImpl?) not implemented
```

Compare against Avalonia 12.2.1 internals in the nuget cache (`~/.nuget/packages/avalonia/12.2.1` or the repo's
restored copies) — decompile/inspect with ilspycmd or read ref assemblies. The Octopus repo pins Avalonia 12.2.1
exactly (`Directory.Packages.props`) and TKCode.Arc is compiled against that exact version — do not downgrade.

## Reference material outside the repo (do not copy in)

- `/tmp/ohos-test/Avalonia.OpenHarmony` — the upstream clone (with Counter sample that works on net9+vendored runtime)
- `/tmp/ohos-test/probe-tree` — net11 retarget of it, which built the working stock-runtime Counter
- `/tmp/ohos-test/ohos_net-opensource` — toolchain origin; docs/BUILD.md, docs/TROUBLESHOOTING.md and
  docs/UPSTREAM.md there are excellent and directly applicable (read TROUBLESHOOTING before debugging runtime issues)

## Definition of done for the first milestone

`hdc install` a HAP whose main view is the real Octopus mobile UI (demo workspace is fine — `DemoWorkspace`
requires no network), rendering correctly and responding to taps on the emulator, proven by screenshots.
TLS/relay sign-in, fonts polish, keyboard/IME and lifecycle are follow-ups.

## Addendum (2026-12-05, second round)

### Counter probe data points (from the original toolchain validation)

- Counter on **net9 + vendored OHOS pack** and on **net11 + stock pack** both render and handle touch on this
  emulator. The net11 stock build is what we use; the vendored .NET 9 pack is NOT needed on API 26.
- A `linux-musl-arm64` console NativeAOT hello-world pushed to `/data/local/tmp` runs under `hdc shell` and prints
  output — quick smoke-test loop for runtime features (crypto, networking) without packaging a HAP.
  NOTE: shell context is not the app sandbox; passing in shell does not prove in-app behavior.

### TLS / libcrypto investigation

- `packaging/ohos/runtime-native/libssl.so.3` is a merged OpenSSL build: it exports the crypto symbols
  (`EVP_sha256` etc., ~9.5 MB) and its only DT_NEEDED is the already-patched `libc.so`.
- .NET's OpenSSL shim still `dlopen`s `libcrypto.so.3` **by soname**; shipping a byte-copy of `libssl.so.3` under
  the name `libcrypto.so.3` satisfies both dlopens (the loader treats them as two libraries — costs ~9.5 MB extra;
  dedup is a polish item, HAP does not preserve symlinks).
- `System.Net.Security.Native` is dropped by the cross targets because of missing GSS symbols — verify what this
  means for SslStream/TLS on .NET 11 before relying on HTTPS (see probe results below when filled in).

### Emulator instability warning

The MateBook Pro 2in1 emulator image lost its hdc forward (port 5555 closed, guest hdcd wedged) after heavy
parallel hdc usage (multiple agent sessions hammering uinput/snapshot/hilog). Recovery: kill the Emulator process
and relaunch:
`nohup /Applications/DevEco-Studio.app/Contents/tools/emulator/Emulator -start "MateBook Pro" -imageRoot ~/Library/Huawei/Sdk -instancePath ~/.Huawei/Emulator/deployed &`
Installed apps persist (userdata qcow2). Serial hdc usage is safer than parallel.

## TLS / libcrypto 实证结论（2026-12-05，真机验证）

**结论：应用内 TLS 需要 Alpine edge aarch64 的 libcrypto3+libssl3 成对分发，vendored 合并版 libssl.so.3（9.5MB）不可用。**

验证过程（NativeAOT 探针，直接 hdc shell 在模拟器执行）：
1. vendored 合并版 `libssl.so.3`（来自 ohos_net-opensource，静态合并 crypto）加载后运行时报
   `Cannot get required symbol OCSP_basic_verify from libssl` 并 SIGABRT —— 静态合并时链接器
   按 libssl 内部引用裁剪了 OCSP 等 crypto 符号，.NET crypto shim 的 dlsym 找不到。
2. 改用 Alpine edge aarch64 `libcrypto3-3.5.10-r0.apk` + `libssl3-3.5.10-r0.apk` 中提取的
   真共享库（libcrypto.so.3 ~4.5MB / libssl.so.3 ~0.85MB），musl loader patch 后：
   - `runtime init ok`（.NET NativeAOT 运行时正常引导）
   - `sha256: BA7816BF8F01CFEA` —— EVP_sha256 全套符号解析正确，"abc" 哈希值正确
3. HTTPS 测试在 hdc shell 上下文报 `Permission denied (octoterm.si:443)` —— 这是 connect()
   被沙箱拒绝：hdc shell uid 没有 ohos.permission.INTERNET。**不是 TLS 失败**。
   module.json5 已补 `ohos.permission.INTERNET`（normal 权限，安装时自动授予），
   应用内 HTTPS 可用性待 relay 登录打通后终验。

操作要点：
- apk 是 tar.gz，`tar -xzf` 直接解；库在 `usr/lib/` 下
- 两个库都要跑 prep_graphics.py 同款 musl patch（libc.musl-aarch64.so.1 → libc.so）
- 替换位置：`packaging/ohos/runtime-native/libcrypto.so.3` + `libssl.so.3`（均已替换，2026-12-05）
- Alpine 源：`https://dl-cdn.alpinelinux.org/alpine/edge/main/aarch64/`（版本会滚动，锁定 3.5.10-r0 已验证）

## 签名打包（2026-12-05 实证）

完整链路已通：华为后台（APP ID `6917623662312681749` / 包名 `si.octoterm.app` / 调试+发布证书 / 调试+发布 Profile / 模拟器 UDID 注册）全部由 CDP 浏览器自动化完成。

- **包名不能含 "ohos"**（华为保留字符），所以是 `si.octoterm.app` 不是 `si.octoterm.ohos`。
- 签名材料在 `~/.octopus/ohos-sign/`（.cer 链 + .p12 私钥 + .p7b profile + 密码文件，不入库）。
- **hvigor 的 signingConfigs 要求 IDE 加密的密码**，明文会静默跳过签名（SignHap 1ms 完成、产出仍是 unsigned）。
  所以 `build-ohos.sh` 走 post-sign：hvigor 出 unsigned HAP 后用 SDK 自带
  `toolchains/lib/hap-sign-tool.jar sign-app -mode localSign -compatibleVersion 26` 本地签名。
- 调试 Profile 绑定了模拟器 UDID（`hdc shell bm get --udid` 获取）；新设备要先进后台"设备"页注册。
- 实证：签名 HAP 在模拟器安装运行正常，系统弹出"是否将应用自动添加至桌面"（签名应用才有的待遇）。

## seccomp SIGSYS 真机闪退修复（2026-12-06，云真机实证诊断）

**症状**：debug 签名 HAP 在模拟器正常运行，但在华为云真机（真实硬件）上一点就闪退。

**诊断**：云真机 hilog 抓到 `DFX_SignalHandler :: signo(31), si_code(1)`（SIGSYS/SYS_SECCOMP），
主线程启动即死。关键细节：DFX 在进程内收到了信号，证明 HarmonyOS seccomp 是 TRAP 语义而非
KILL_PROCESS——但这不影响结论，因为没有任何 handler 时进程照样死。

**根因**：真实设备的应用沙箱 enforce seccomp 白名单（模拟器 API 26 不 enforce）。
stock linux-musl .NET 运行时 GC 启动时用 `get_mempolicy` 探测 NUMA，该 syscall 不在白名单。
上游 dotnet/runtime #134670 的修法是 TARGET_OPENHARMONY 编译时裁掉 NUMA（同 Android 待遇），
但 stock linux-musl arm64 构建没有这一层。同一白名单还杀 rseq(293)/clone3(435)/close_range(436)
（dotnet/runtime #132953 的真机审计）。

**修复**：`toolchain/seccompfix.c` —— 链接时劫持 libc `syscall()` 符号。NativeAOT 最终链接成
单个 .so，本对象文件作为普通链接输入（`OpenHarmonyCross.targets` 的 LinkerArg），其 `syscall`
定义优先于动态 libc.so，.NET 运行时静态库内所有 caller 全部绑定到我们的实现。黑名单 syscall
直接返回 ENOSYS（musl/.NET 对"不支持"的标准语义，NUMA 自动禁用、rseq/clone3/close_range
走 fallback），其余原样透传 svc。

**验证方法**（二进制实证，模拟器无法验证 seccomp 本身）：反汇编成品 .so，整个 53MB 二进制
只有一条 `svc` 指令（证明运行时所有系统调用都经 `syscall()` 单点），其前置逻辑可见
`sub x8, x0, #235` 位图测试（bit0-2=mbind/get/set_mempolicy，bit58=rseq）与
`sub x8, x0, #435; cmp x8, #2`（clone3/close_range）及 `mov w19, #38`(ENOSYS) 注入。

## CI 发布流水线（2026-12-06）

`.github/workflows/release.yml` 的 `ohos` job 在 ubuntu-latest 上端到端构建并发布签名 HAP。
要点与坑：

1. **工具链**：华为 command-line-tools 26.0.0.821（含 API 26 SDK + hvigorw + ohpm + node），
   从 ErBWs/ohos-sdk 镜像下载（官方包的 repack，分卷 .aa+.ab 合并，sha256 pin 在 workflow env）。
   actions/cache 按版本缓存 `~/command-line-tools`（解压后数 GB，只随 API 版本失效）。
   `build-ohos.sh` 通过 `OHOS_CLT_ROOT` 环境变量识别 command-line-tools 布局
   （bin/ + tool/node/bin + sdk/），不传则走 macOS DevEco Studio 布局。
2. **大二进制资产不入库**：`prebuilt/`（musl 图形库）、`runtime-native/`（Alpine libcrypto/libssl/icu）、
   `ghostty/dist/libghostty-vt.so` 镜像在本仓库 release `ohos-native-assets-v1`（sha256 pin 在 workflow）。
   更新资产时重新打包这三个目录、新建 assets release、更新 workflow 里的 sha256。
3. **签名**：四个仓库 secret —— `OHOS_KEYSTORE`（base64 的 release .p12）、`OHOS_KEYSTORE_PASSWORD`、
   `OHOS_CERTIFICATE`（base64 .cer）、`OHOS_PROFILE`（base64 .p7b）。CI 把它们写进临时目录
   并用 `OHOS_SIGN_DIR` 指给 build-ohos.sh。tag 发布 fail-closed：签不出 signed.hap 就直接失败，
   不会静默发布 unsigned 包。本地材料仍在 `~/.octopus/ohos-sign/`。
4. **发布产物**：`Octopus-<v>-ohos-arm64.hap`，进 GitHub release 和 octoterm.si 文件托管，
   但**不进 update.json**（OHOS 端还没实现自更新；make-update-manifest.py 的 pattern 也不匹配它）。
5. **VERSION 环境变量陷阱**（与 android job 相同）：workflow 的 VERSION 会被 MSBuild 当成 $(Version)，
   CI 里通过 `OCTOPUS_VERSION` 显式传 `-p:Version`。

## 真实业务接线与原生能力补齐

- **真实 `MobileRemote` 默认启用**：`OhosPlatform.Configure` 默认使用 `OhosMobileStore`（AES-256-GCM 落盘加密、`0600` 权限、原子写入，保留 `IOhosSecretCipher` 接缝便于后续切换 HUKS / Asset Store）初始化真实 `MobileRemote` 并接线 `MobileHost.Workspace` 与 `MobileHost.Account`。需要离线演示时设置环境变量 `OCTOPUS_OHOS_DEMO=1` 回退到 `DemoWorkspace` / `DemoAccount`。
- **TLS 根证书回退**：嵌入 `ca_roots.pem` 并配置 `RelayHttp.HandlerFactory` 与 `RelayHttp.WebSocketCertificateValidationCallback`（同时在 `SSL_CERT_DIR` 未设置且 `/etc/security/certificates` 存在时补齐默认目录），避免 Alpine musl OpenSSL 在 HarmonyOS 沙箱因缺失 `/etc/ssl/certs` 导致证书链校验失败；`build-ohos.sh` 现已强制校验 `libcrypto.so.3` / `libssl.so.3` 存在且已 patch 掉 `libc.musl-*` 依赖。
- **`octopus://` 深链与 OAuth 回跳**：`Hap-template/entry/src/main/module.json5` 已在独立 skill 中声明 `octopus` URI scheme；通过独立 N-API 扩展库 `liboctopus_ohos_bridge.so`（不改 `src/Avalonia.OpenHarmony/`）在 `EntryAbility.onCreate` / `onNewWant` 中将 `want.uri` 转发给 C# 导出的 `avaoh_open_uri` -> `MobileHost.HandleDeepLink`，同时将 `filesDir`、`deviceInfo` 与 `bundleManager` 版本注入环境变量供 `OhosDeviceInfo` / `OhosDiagnosticsPlatform` 读取。
- **文件下载与诊断日志导出**：`OhosFileDownload` 与 `OhosDiagnosticsPlatform.ShareFileAsync` 均优先通过 `OpenHarmonyStorageProvider.SaveFilePickerAsync`（`DocumentViewPicker.save`）保存文件；下载在系统选择器异常时回退到 `<dataDirectory>/downloads/` 原子落盘，诊断导出在选择器不可用时尝试 `OpenHarmonyLauncher.LaunchFileAsync`。
- **安全降级项**：Scan Kit（扫码）、AudioCapturer/Core Speech Kit（语音）、SensorServiceKit（触觉反馈）与自更新目前在 HAP 模板中尚无原生 Kit 依赖，均保持安全降级且不暴露误导入口。
