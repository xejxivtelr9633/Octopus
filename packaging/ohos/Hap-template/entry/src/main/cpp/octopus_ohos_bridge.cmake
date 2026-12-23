add_library(octopus_ohos_bridge SHARED octopus_ohos_bridge.cpp)
target_compile_features(octopus_ohos_bridge PRIVATE cxx_std_17)
target_compile_definitions(octopus_ohos_bridge PRIVATE AVALONIA_OHOS_APP_LIBRARY="${AVALONIA_OHOS_APP_LIBRARY}")
target_link_libraries(octopus_ohos_bridge PRIVATE libace_napi.z.so libhilog_ndk.z.so libdl.so)
