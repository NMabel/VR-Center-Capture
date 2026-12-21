#pragma once
#include <cstdint>

constexpr uint32_t VMT_GAME_MAX_SLOTS = 4;

#pragma pack(push, 1)
struct SharedGameHeader
{
    static constexpr uint32_t kMagic = 0x564D4731u; // 'VMG1'
    static constexpr uint32_t kVersion = 1;
    static constexpr const wchar_t* kMmfName = L"Local\\VMT_GameCapture";

    uint32_t magic;
    uint32_t version;
    uint64_t frameIndex;       // increments when a new eye pair is captured
    uint32_t processId;        // game process PID
    uint32_t width;            // per-eye capture width
    uint32_t height;           // per-eye capture height
    uint32_t colorFormat;      // DXGI_FORMAT of shared color textures
    uint32_t depthFormat;      // DXGI_FORMAT of shared depth textures (SRV-readable)
    uint32_t depthReversedZ;   // 1 = near at 1.0/far at 0.0
    float nearZ;
    float farZ;
    uint32_t sequence;         // seqlock: odd while updating, even when stable
    uint32_t slotCount;        // number of published ring slots per eye
    uint64_t leftColor[VMT_GAME_MAX_SLOTS];
    uint64_t leftDepth[VMT_GAME_MAX_SLOTS];
    uint64_t rightColor[VMT_GAME_MAX_SLOTS];
    uint64_t rightDepth[VMT_GAME_MAX_SLOTS];
    uint32_t eyeState;         // bit0 = left captured, bit1 = right captured
    uint32_t depthDoubleWide;  // 1 = leftDepth/rightDepth are one 2*width wide texture (right eye = right half)
};
#pragma pack(pop)
