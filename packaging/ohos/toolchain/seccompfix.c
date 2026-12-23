// seccompfix.c — HarmonyOS app-sandbox seccomp workaround for the .NET runtime.
//
// HarmonyOS real devices (unlike the API 26 emulator) enforce the app seccomp
// whitelist with SECCOMP_RET_TRAP-style SIGSYS kills. The musl/linux .NET runtime
// probes NUMA support via get_mempolicy at GC startup, which is not whitelisted,
// so the process dies instantly on launch (observed: signo 31, si_code 1/SYS_SECCOMP
// on the main thread of si.octoterm.app).
//
// The upstream fix (dotnet/runtime #134670, TARGET_OPENHARMONY) compiles the NUMA
// paths out, but stock linux-musl builds don't have it. Instead we interpose the
// libc syscall() symbol at static link time: this object file is linked into the
// final shared library, so every internal caller of syscall() resolves to this
// implementation. Syscalls known to be seccomp-killed on HarmonyOS are emulated
// as ENOSYS — the exact "not supported" contract musl and the .NET runtime already
// handle with graceful fallbacks (NUMA disabled, rseq/clone3/close_range fallback).
// Everything else is forwarded to the kernel with a raw svc.
//
// Syscall numbers are the asm-generic table used by aarch64 (verified against the
// OHOS sysroot headers, see packaging/ohos/toolchain/seccompfix.c references in
// PORTING-NOTES.md).

#include <stdarg.h>
#include <errno.h>

// Blocked on HarmonyOS app seccomp whitelist (observed/audited by the dotnet/runtime
// OpenHarmony porting effort):
//   235 mbind, 236 get_mempolicy, 237 set_mempolicy — NUMA probing, kills at startup
//   293 rseq — musl falls back when ENOSYS
//   435 clone3, 436 close_range — musl/runtime fall back when ENOSYS
static int ohos_seccomp_blocked(long n)
{
    switch (n) {
    case 235: // mbind
    case 236: // get_mempolicy
    case 237: // set_mempolicy
    case 293: // rseq
    case 435: // clone3
    case 436: // close_range
        return 1;
    default:
        return 0;
    }
}

static long ohos_raw_syscall6(long n, long a, long b, long c, long d, long e, long f)
{
    register long x0 __asm__("x0") = a;
    register long x1 __asm__("x1") = b;
    register long x2 __asm__("x2") = c;
    register long x3 __asm__("x3") = d;
    register long x4 __asm__("x4") = e;
    register long x5 __asm__("x5") = f;
    register long x8 __asm__("x8") = n;
    __asm__ volatile(
        "svc #0"
        : "+r"(x0)
        : "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5), "r"(x8)
        : "memory", "cc");
    return x0;
}

// Interposed libc syscall(). Must replicate musl's contract: invoke the kernel,
// translate negative in-range results to errno + return -1.
long syscall(long n, ...)
{
    va_list ap;
    va_start(ap, n);
    long a = va_arg(ap, long);
    long b = va_arg(ap, long);
    long c = va_arg(ap, long);
    long d = va_arg(ap, long);
    long e = va_arg(ap, long);
    long f = va_arg(ap, long);
    va_end(ap);

    if (ohos_seccomp_blocked(n)) {
        errno = ENOSYS;
        return -1;
    }

    long ret = ohos_raw_syscall6(n, a, b, c, d, e, f);
    if (ret < 0 && ret >= -4095) {
        errno = (int)-ret;
        return -1;
    }
    return ret;
}
