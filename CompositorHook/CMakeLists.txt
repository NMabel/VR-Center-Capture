cmake_minimum_required(VERSION 3.20)

project(VMTHook LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "This project must be built for x64 (64-bit).")
endif()

include(FetchContent)
FetchContent_Declare(
    minhook
    GIT_REPOSITORY https://github.com/TsudaKageyu/minhook.git
    GIT_TAG        v1.3.3
)
FetchContent_MakeAvailable(minhook)

add_library(VMTHook SHARED
    src/dllmain.cpp
    src/SharedEyeHeader.h
    ${minhook_SOURCE_DIR}/src/buffer.c
    ${minhook_SOURCE_DIR}/src/hook.c
    ${minhook_SOURCE_DIR}/src/trampoline.c
    ${minhook_SOURCE_DIR}/src/hde/hde64.c
)

target_include_directories(VMTHook PRIVATE
    ${minhook_SOURCE_DIR}/include
    ${minhook_SOURCE_DIR}/src
)

target_link_libraries(VMTHook PRIVATE
    d3d11
    dxgi
)

target_compile_definitions(VMTHook PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

add_executable(VMTInjector
    src/injector.cpp
)

target_compile_definitions(VMTInjector PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

add_library(GameCaptureHook SHARED
    src/GameHook.cpp
    src/SharedGameHeader.h
    ${minhook_SOURCE_DIR}/src/buffer.c
    ${minhook_SOURCE_DIR}/src/hook.c
    ${minhook_SOURCE_DIR}/src/trampoline.c
    ${minhook_SOURCE_DIR}/src/hde/hde64.c
)

target_include_directories(GameCaptureHook PRIVATE
    ${minhook_SOURCE_DIR}/include
    ${minhook_SOURCE_DIR}/src
)

target_link_libraries(GameCaptureHook PRIVATE
    d3d11
    dxgi
)

target_compile_definitions(GameCaptureHook PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

add_executable(GameHookSmoke
    src/GameHookSmoke.cpp
)

target_link_libraries(GameHookSmoke PRIVATE
    d3d11
    dxgi
)

target_compile_definitions(GameHookSmoke PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

add_subdirectory(openxr)
