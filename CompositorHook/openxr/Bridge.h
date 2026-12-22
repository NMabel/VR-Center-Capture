#pragma once
#define XR_USE_PLATFORM_WIN32
#define XR_USE_GRAPHICS_API_D3D11
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <openxr/openxr.h>
#include <openxr/openxr_platform.h>
#include <openxr/openxr_loader_negotiation.h>
#include <cstdint>

using Microsoft::WRL::ComPtr;
constexpr char LayerName[] = "XR_APILAYER_VMT_capture";
constexpr wchar_t MappingName[] = L"Local\\VMT_OpenXR_D3D11_v2";
constexpr uint32_t Magic = 0x31525856; // VXR1
struct Eye { XrPosef pose; XrFovf fov; };
struct ViewInfo {
    uint32_t width,height,colorFormat,colorSamples,depthFormat,depthSamples,depthWidth,depthHeight;
    float nearZ,farZ;
};
struct Frame {
    uint32_t magic, pid, width, height;
    uint64_t handle, generation, ticks;
    int64_t displayTime;
    LUID adapter;
    uint32_t depth, reserved;
    Eye eyes[2];
    ViewInfo info[2];
    char runtime[XR_MAX_RUNTIME_NAME_SIZE];
};
struct Channel {
    volatile LONG requestMs;  // desktop heartbeat, modulo 2^32
    volatile LONG sequence;
    Frame frame;
};
static_assert(sizeof(Eye)==44 && sizeof(Frame)==360 && sizeof(Channel)==368);
static_assert(offsetof(Frame,eyes)==64);

struct Mapping {
    HANDLE file{};
    Channel* data{};
    bool open() {
        if (data) return true;
        file = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, MappingName);
        if (!file) return false;
        data = static_cast<Channel*>(MapViewOfFile(file,FILE_MAP_READ | FILE_MAP_WRITE,0,0,sizeof(Channel)));
        if (!data) close();
        return data != nullptr;
    }
    void close() {
        if (data) UnmapViewOfFile(data);
        if (file) CloseHandle(file);
        data = nullptr; file = nullptr;
    }
    ~Mapping() { close(); }
};
