#include <dlfcn.h>
#include <stddef.h>

/*
 * .NET 11's prebuilt libSystem.Security.Cryptography.Native.Apple.a (pal_swiftbindings.o)
 * was compiled with -target *-apple-macos14.0, so swiftc emitted calls to two Swift 5.9+
 * runtime entry points that do not exist in /usr/lib/swift/libswiftCore.dylib on macOS 13.x:
 *   - _swift_getTypeByMangledNameInContext2
 *   - _swift_getTypeByMangledNameInContextInMetadataState2
 *
 * Their signatures and SwiftCC register ABI are identical to the macOS 10.15+ entry points
 * without the "2" suffix, and pal_swiftbindings.o only calls them with context=NULL and
 * genericArgs=NULL for Swift 5.0 CryptoKit/Foundation types.
 *
 * Linking these hidden shims statically ahead of -lswiftCore eliminates the hard dyld import
 * of the macOS 14+ symbols so binaries launch on macOS 13, while still delegating to the
 * real macOS 14+ symbols via dlsym(RTLD_DEFAULT, ...) when running on macOS 14+.
 */

typedef const void *(__attribute__((swiftcall)) *swift_get_type_fn)(
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs);

typedef const void *(__attribute__((swiftcall)) *swift_get_type_in_state_fn)(
    size_t metadataState,
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs);

extern const void *__attribute__((swiftcall)) swift_getTypeByMangledNameInContext(
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs);

extern const void *__attribute__((swiftcall)) swift_getTypeByMangledNameInContextInMetadataState(
    size_t metadataState,
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs);

__attribute__((visibility("hidden"), swiftcall))
const void *swift_getTypeByMangledNameInContext2(
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs)
{
    static swift_get_type_fn cached = NULL;
    swift_get_type_fn fn = __atomic_load_n(&cached, __ATOMIC_ACQUIRE);
    if (!fn) {
        fn = (swift_get_type_fn)dlsym(RTLD_DEFAULT, "swift_getTypeByMangledNameInContext2");
        if (!fn || fn == swift_getTypeByMangledNameInContext2) {
            fn = swift_getTypeByMangledNameInContext;
        }
        __atomic_store_n(&cached, fn, __ATOMIC_RELEASE);
    }
    return fn(typeNameStart, typeNameLength, context, genericArgs);
}

__attribute__((visibility("hidden"), swiftcall))
const void *swift_getTypeByMangledNameInContextInMetadataState2(
    size_t metadataState,
    const char *typeNameStart,
    size_t typeNameLength,
    const void *context,
    const void *const *genericArgs)
{
    static swift_get_type_in_state_fn cached = NULL;
    swift_get_type_in_state_fn fn = __atomic_load_n(&cached, __ATOMIC_ACQUIRE);
    if (!fn) {
        fn = (swift_get_type_in_state_fn)dlsym(
            RTLD_DEFAULT, "swift_getTypeByMangledNameInContextInMetadataState2");
        if (!fn || fn == swift_getTypeByMangledNameInContextInMetadataState2) {
            fn = swift_getTypeByMangledNameInContextInMetadataState;
        }
        __atomic_store_n(&cached, fn, __ATOMIC_RELEASE);
    }
    return fn(metadataState, typeNameStart, typeNameLength, context, genericArgs);
}
