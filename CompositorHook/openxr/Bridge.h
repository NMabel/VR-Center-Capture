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
#include <cwchar>

using Microsoft::WRL::ComPtr;
constexpr char LayerName[] = "XR_APILAYER_VMT_capture";
constexpr wchar_t MappingName[] = L"Local\\VMT_OpenXR_D3D11_v5";
constexpr uint32_t Magic = 0x31525856; // VXR1
struct Eye { XrPosef pose; XrFovf fov; };
struct ViewInfo {
    uint32_t width,height,colorFormat,colorSamples,depthFormat,depthSamples,depthWidth,depthHeight;
    float nearZ,farZ;
    uint32_t attached,metadata,stage,error;
    float minDepth,maxDepth;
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
    uint32_t extension,layout,depthChains,matching,request,manual,stage,error;
};
struct LayerRecord {
    int32_t type;
    uint32_t flags, space, views;
    XrPosef pose;
    float width,height,radius;
};
struct LayerReport { uint32_t count, recorded; LayerRecord items[16]; };
static_assert(sizeof(LayerRecord)==56 && sizeof(LayerReport)==904);
struct Channel {
    volatile LONG requestMs;  // desktop heartbeat, modulo 2^32
    volatile LONG sequence;
    Frame frame;
    volatile LONG request; // 1 = raw Z, 2..1000 = manual reversed-Z near in millimetres
    volatile LONG pid, state, error, tick, reserved;
    // Consumer publishes a new ticket last. One ticket permits at most one publication.
    volatile LONG ticket, options, cap, budgetMiB;
    volatile LONG completed, skipped, estimateMiB, availableMiB;
    volatile LONG copyUs, packUs, intervalUs, published;
    volatile LONG gpuFirstCopyUs, gpuPackUs;
    LayerReport layers;
};
static_assert(sizeof(Eye)==44 && sizeof(Frame)==440 && sizeof(Channel)==1432);
static_assert(offsetof(Frame,eyes)==64 && offsetof(Channel,request)==448);

struct Mapping {
    HANDLE file{};
    Channel* data{};
    bool open() {
        if (data) return true;
        wchar_t name[96],tag[16]{};
        auto n=GetEnvironmentVariableW(L"VMT_XR_TEST_CHANNEL",tag,16);
        if(n && n<16 && _wtol(tag)>0) swprintf_s(name,L"%s_%ld",MappingName,_wtol(tag));
        else wcscpy_s(name,MappingName);
        file = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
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
