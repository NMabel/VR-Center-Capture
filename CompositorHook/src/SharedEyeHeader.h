#pragma once
#include <cstdint>

constexpr uint32_t VMT_MAX_EYE_SLOTS = 8;

#pragma pack(push, 1)
struct SharedEyeHeader
{
    uint32_t magic;          // 0x564D5431 ('VMT1')
    uint32_t version;        // 1
    uint64_t frameIndex;     // Monotonic counter incremented when a new eye frame is observed
    uint64_t leftHandle;     // IDXGIResource::GetSharedHandle() for left eye (slot 0)
    uint64_t rightHandle;    // IDXGIResource::GetSharedHandle() for right eye (slot 0)
    uint32_t width;          // Texture width in pixels
    uint32_t height;         // Texture height in pixels
    uint32_t dxgiFormat;     // DXGI_FORMAT of the shared textures
    uint32_t compositorPid;  // PID of vrcompositor.exe
    uint32_t slotCount;      // Number of valid stereo slots in leftHandles/rightHandles
    uint32_t sequence;       // Seqlock: odd while the header is being updated, even when stable
    uint64_t leftHandles[VMT_MAX_EYE_SLOTS];
    uint64_t rightHandles[VMT_MAX_EYE_SLOTS];
};
#pragma pack(pop)

constexpr uint32_t VMT_MAGIC = 0x564D5431u;
constexpr uint32_t VMT_VERSION = 1u;
constexpr wchar_t VMT_MMF_NAME[] = L"Local\\VMT_RawEyes";
