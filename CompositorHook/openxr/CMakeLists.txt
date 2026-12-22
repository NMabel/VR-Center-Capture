# Generated Khronos headers, OpenXR-SDK release-1.1.53 (75c53b6).
file(GLOB SDK_FXC "C:/Program Files (x86)/Windows Kits/10/bin/*/x64/fxc.exe")
list(SORT SDK_FXC COMPARE NATURAL ORDER DESCENDING)
list(GET SDK_FXC 0 FXC)
add_custom_command(OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/Pack.h"
    COMMAND "${FXC}" /nologo /T cs_5_0 /E main /Vn g_pack /Fh "${CMAKE_CURRENT_BINARY_DIR}/Pack.h" "${CMAKE_CURRENT_SOURCE_DIR}/Pack.hlsl"
    DEPENDS Pack.hlsl VERBATIM)
add_library(VMTOpenXRLayer SHARED Layer.cpp Bridge.h "${CMAKE_CURRENT_BINARY_DIR}/Pack.h")
target_compile_definitions(VMTOpenXRLayer PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX)
target_include_directories(VMTOpenXRLayer PRIVATE include "${CMAKE_CURRENT_BINARY_DIR}")
target_link_libraries(VMTOpenXRLayer PRIVATE d3d11 dxgi)
set_property(TARGET VMTOpenXRLayer PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_executable(VMTOpenXRSmoke EXCLUDE_FROM_ALL Smoke.cpp)
target_include_directories(VMTOpenXRSmoke PRIVATE include)
target_link_libraries(VMTOpenXRSmoke PRIVATE d3d11)
add_dependencies(VMTOpenXRSmoke VMTOpenXRLayer)
