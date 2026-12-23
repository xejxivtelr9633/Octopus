#include <cstdint>
#include <cstdlib>
#include <dlfcn.h>
#include <hilog/log.h>
#include <napi/native_api.h>
#include <string>

namespace {
constexpr char Tag[] = "OctopusOHOS";
constexpr unsigned LogDomain = 0x0202;
constexpr size_t MaxUriBytes = 65536;
constexpr size_t MaxEnvBytes = 4096;

struct AppExtension {
    AppExtension()
    {
        handle = dlopen(AVALONIA_OHOS_APP_LIBRARY, RTLD_NOW | RTLD_LOCAL);
        if (handle == nullptr) {
            OH_LOG_Print(LOG_APP, LOG_ERROR, LogDomain, Tag, "dlopen %{public}s failed: %{public}s",
                AVALONIA_OHOS_APP_LIBRARY, dlerror());
            return;
        }
        openUri = reinterpret_cast<decltype(openUri)>(dlsym(handle, "avaoh_open_uri"));
        if (openUri == nullptr) {
            OH_LOG_Print(LOG_APP, LOG_WARN, LogDomain, Tag, "dlsym avaoh_open_uri not found");
        }
    }

    // Keep the NativeAOT library handle loaded for the process lifetime.
    void* handle = nullptr;
    int32_t (*openUri)(const char*, int32_t) = nullptr;
};

AppExtension& App()
{
    static AppExtension app;
    return app;
}

bool ReadUtf8String(napi_env env, napi_value value, size_t maxLength, std::string& output)
{
    napi_valuetype type = napi_undefined;
    if (napi_typeof(env, value, &type) != napi_ok || type != napi_string) {
        return false;
    }
    size_t length = 0;
    if (napi_get_value_string_utf8(env, value, nullptr, 0, &length) != napi_ok || length > maxLength) {
        return false;
    }
    std::string buffer(length, '\0');
    if (length > 0 && napi_get_value_string_utf8(env, value, buffer.data(), buffer.size() + 1, &length) != napi_ok) {
        return false;
    }
    output = std::move(buffer);
    return true;
}

void SetEnvIfNonEmpty(const char* name, const std::string& value)
{
    if (!value.empty()) {
        setenv(name, value.c_str(), 1);
    }
}

napi_value ConfigureEnvironment(napi_env env, napi_callback_info info)
{
    size_t count = 4;
    napi_value args[4];
    if (napi_get_cb_info(env, info, &count, args, nullptr, nullptr) != napi_ok || count != 4) {
        napi_throw_error(env, nullptr, "Expected filesDir, deviceModel, osVersion, and appVersion.");
        return nullptr;
    }

    std::string filesDir;
    std::string deviceModel;
    std::string osVersion;
    std::string appVersion;
    if (!ReadUtf8String(env, args[0], MaxEnvBytes, filesDir) ||
        !ReadUtf8String(env, args[1], MaxEnvBytes, deviceModel) ||
        !ReadUtf8String(env, args[2], MaxEnvBytes, osVersion) ||
        !ReadUtf8String(env, args[3], MaxEnvBytes, appVersion)) {
        napi_throw_error(env, nullptr, "Expected valid UTF-8 strings for environment configuration.");
        return nullptr;
    }

    SetEnvIfNonEmpty("OCTOPUS_OHOS_FILES_DIR", filesDir);
    SetEnvIfNonEmpty("OCTOPUS_OHOS_DEVICE_MODEL", deviceModel);
    SetEnvIfNonEmpty("OCTOPUS_OHOS_OS_VERSION", osVersion);
    SetEnvIfNonEmpty("OCTOPUS_OHOS_APP_VERSION", appVersion);
    return nullptr;
}

napi_value OpenUri(napi_env env, napi_callback_info info)
{
    size_t count = 1;
    napi_value argument = nullptr;
    std::string uri;
    if (napi_get_cb_info(env, info, &count, &argument, nullptr, nullptr) != napi_ok || count != 1 ||
        !ReadUtf8String(env, argument, MaxUriBytes, uri) || uri.empty()) {
        napi_value falseResult = nullptr;
        napi_get_boolean(env, false, &falseResult);
        return falseResult;
    }

    const auto callback = App().openUri;
    const bool accepted = callback != nullptr && callback(uri.c_str(), static_cast<int32_t>(uri.size())) != 0;
    napi_value result = nullptr;
    napi_get_boolean(env, accepted, &result);
    return result;
}

napi_value Init(napi_env env, napi_value exports)
{
    const napi_property_descriptor properties[] = {
        {"configureEnvironment", nullptr, ConfigureEnvironment, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"openUri", nullptr, OpenUri, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    if (napi_define_properties(env, exports, sizeof(properties) / sizeof(properties[0]), properties) != napi_ok) {
        napi_throw_error(env, nullptr, "Could not export the Octopus OpenHarmony bridge.");
        return nullptr;
    }
    return exports;
}

napi_module module = {1, 0, nullptr, Init, "octopus_ohos_bridge", nullptr, {nullptr}};
}

extern "C" __attribute__((constructor)) void RegisterOctopusOhosBridge()
{
    napi_module_register(&module);
}
