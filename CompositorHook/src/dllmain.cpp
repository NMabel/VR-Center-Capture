#include <windows.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <MinHook.h>

#include <atomic>
#include <algorithm>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "SharedEyeHeader.h"

#include "CaptureDemand.h"
namespace
{
    struct TrackedTexture
    {
        uint32_t width = 0;
        uint32_t height = 0;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
        std::chrono::steady_clock::time_point lastSeen{};
        int eye = -1; // 0 = left, 1 = right, -1 = unclassified
        int slot = -1;
        uint64_t sharedHandle = 0;
    };

    struct EyeKey
    {
        uint32_t width = 0;
        uint32_t height = 0;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
    };

    constexpr UINT kMaxTrackedSrvSlots = 32;

    std::mutex g_mutex;
    std::unordered_map<ID3D11Texture2D*, TrackedTexture> g_candidates;
    std::unordered_set<void*> g_hookedTargets;
    std::chrono::steady_clock::time_point g_lastCleanup{};

    uint32_t g_eyeWidth = 0;
    uint32_t g_eyeHeight = 0;
    DXGI_FORMAT g_eyeFormat = DXGI_FORMAT_UNKNOWN;
    std::chrono::steady_clock::time_point g_lastLockedEyeSeen{};

    bool g_hasPendingPair = false;
    EyeKey g_pendingPair{};
    std::chrono::steady_clock::time_point g_pendingPairSince{};
    std::chrono::steady_clock::time_point g_pendingPairLastSeen{};

    std::chrono::steady_clock::time_point g_lastEyeDrawTime{};
    int g_lastEyeDrawEye = -1;

    // Evidence that a given texture shape is drawn as a left/right pair: either two
    // candidate textures of that shape are bound in one draw, or consecutive draws
    // bind different textures of the same shape. Overlay/dashboard surfaces rarely
    // alternate like that, the game's per-eye passes always do.
    struct DrawnShapeInfo
    {
        uint32_t width = 0;
        uint32_t height = 0;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
        ID3D11Texture2D* lastTexture = nullptr; // pointer value only, never dereferenced
        std::chrono::steady_clock::time_point lastDraw{};
        std::chrono::steady_clock::time_point lastPair{};
    };
    std::vector<DrawnShapeInfo> g_drawnShapes;
    std::unordered_set<uint64_t> g_loggedShapes;
    std::chrono::steady_clock::time_point g_lastPublishLog{};

    uint64_t g_publishedLeft[VMT_MAX_EYE_SLOTS] = {};
    uint64_t g_publishedRight[VMT_MAX_EYE_SLOTS] = {};
    uint32_t g_publishedSlots = 0;

    HANDLE g_mmfHandle = nullptr;
    SharedEyeHeader* g_mmfView = nullptr;
    std::atomic<uint64_t> g_frameIndex{ 0 };
    CaptureDemand demand;
    std::atomic<bool> g_running{ true };
    std::atomic<bool> g_active{ false };
    HANDLE g_instanceMutex = nullptr;

    // Per-thread shadow of the currently bound pixel shader resources. Only textures
    // that are tracked legacy-shared eye textures are recorded here.
    thread_local ID3D11Texture2D* tl_eyeTex[kMaxTrackedSrvSlots]{};
    thread_local bool tl_eyePending = false;

    using FnOpenSharedResource = HRESULT(STDMETHODCALLTYPE*)(ID3D11Device*, HANDLE, REFIID, void**);
    using FnOpenSharedResource1 = HRESULT(STDMETHODCALLTYPE*)(ID3D11Device1*, HANDLE, REFIID, void**);
    using FnSetShaderResources = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, ID3D11ShaderResourceView* const*);
    using FnCopyResource = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, ID3D11Resource*);
    using FnCopySubresourceRegion = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*);
    using FnDrawIndexed = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT);
    using FnDraw = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT);
    using FnDrawIndexedInstanced = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT);
    using FnDrawInstanced = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT);

    FnOpenSharedResource g_origOpenSharedResource = nullptr;
    FnOpenSharedResource1 g_origOpenSharedResource1 = nullptr;
    FnSetShaderResources g_origPSSetShaderResources = nullptr;
    FnSetShaderResources g_origCSSetShaderResources = nullptr;
    FnCopyResource g_origCopyResource = nullptr;
    FnCopySubresourceRegion g_origCopySubresourceRegion = nullptr;
    FnDrawIndexed g_origDrawIndexed = nullptr;
    FnDraw g_origDraw = nullptr;
    FnDrawIndexedInstanced g_origDrawIndexedInstanced = nullptr;
    FnDrawInstanced g_origDrawInstanced = nullptr;

    void LogMsg(const char* fmt, ...)
    {
        wchar_t tempPath[MAX_PATH]{};
        if (!GetTempPathW(MAX_PATH, tempPath))
            return;
        wchar_t logFile[MAX_PATH]{};
        swprintf_s(logFile, L"%sVMTHook.log", tempPath);

        FILE* f = nullptr;
        if (_wfopen_s(&f, logFile, L"a") == 0 && f)
        {
            va_list args;
            va_start(args, fmt);
            vfprintf(f, fmt, args);
            va_end(args);
            fprintf(f, "\n");
            fclose(f);
        }
    }

    bool IsCandidateEyeFormat(DXGI_FORMAT fmt)
    {
        switch (fmt)
        {
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8A8_UNORM:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
        case DXGI_FORMAT_R10G10B10A2_UNORM:
            return true;
        default:
            return false;
        }
    }

    bool IsCandidateEyeDesc(const D3D11_TEXTURE2D_DESC& desc)
    {
        if (desc.Width < 800 || desc.Height < 800)
            return false;
        if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0)
            return false;
        // The mirror copies subresource 0 directly, which requires a single-sample 2D texture.
        if (desc.SampleDesc.Count != 1 || desc.ArraySize != 1)
            return false;
        return IsCandidateEyeFormat(desc.Format);
    }

    bool IsLegacySharedResource(const D3D11_TEXTURE2D_DESC& desc)
    {
        // Legacy shared handles are process-independent and can be opened directly
        // by the mirror application with ID3D11Device::OpenSharedResource.
        return (desc.MiscFlags & D3D11_RESOURCE_MISC_SHARED) != 0;
    }

    bool SameKey(const EyeKey& a, const EyeKey& b)
    {
        return a.width == b.width && a.height == b.height && a.format == b.format;
    }

    uint64_t ShapeKey(uint32_t width, uint32_t height, DXGI_FORMAT format)
    {
        return (static_cast<uint64_t>(format) << 48) ^
            (static_cast<uint64_t>(width) << 24) ^ static_cast<uint64_t>(height);
    }

    bool HasDrawnEvidence(const EyeKey& key, std::chrono::steady_clock::time_point now)
    {
        for (const auto& shape : g_drawnShapes)
        {
            if (shape.width != key.width || shape.height != key.height || shape.format != key.format)
                continue;
            if (shape.lastPair.time_since_epoch().count() == 0)
                return false;
            return std::chrono::duration_cast<std::chrono::milliseconds>(now - shape.lastPair).count() < 500;
        }
        return false;
    }

    bool IsBgraFormat(DXGI_FORMAT fmt)
    {
        return fmt == DXGI_FORMAT_B8G8R8A8_UNORM || fmt == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
    }

    // SteamVR's own internal render targets and overlays use BGRA; game eye textures
    // are usually RGBA. Within the same format class, a stereo pair with more active
    // swapchain buffers is the real game scene; resolution breaks ties.
    bool IsBetterPair(const EyeKey& candidate, const EyeKey& current,
        std::chrono::steady_clock::time_point now)
    {
        struct Score
        {
            int preferredFormat;
            int activeTextures;
            uint64_t area;
        };

        auto score = [&](const EyeKey& key)
        {
            Score s{};
            s.preferredFormat = IsBgraFormat(key.format) ? 0 : 1;
            s.area = static_cast<uint64_t>(key.width) * key.height;
            for (const auto& kv : g_candidates)
            {
                if (kv.second.width == key.width && kv.second.height == key.height &&
                    kv.second.format == key.format &&
                    std::chrono::duration_cast<std::chrono::milliseconds>(now - kv.second.lastSeen).count() < 500)
                {
                    ++s.activeTextures;
                }
            }
            return s;
        };

        const Score a = score(candidate);
        const Score b = score(current);
        if (a.preferredFormat != b.preferredFormat) return a.preferredFormat > b.preferredFormat;
        if (a.activeTextures != b.activeTextures) return a.activeTextures > b.activeTextures;
        return a.area > b.area;
    }

    bool HasActiveStereoPairFor(uint32_t width, uint32_t height, DXGI_FORMAT format, ID3D11Texture2D* currentTex,
        std::chrono::steady_clock::time_point now)
    {
        int active = 0;
        for (const auto& kv : g_candidates)
        {
            if (kv.first == currentTex)
                continue;
            if (kv.second.width == width && kv.second.height == height && kv.second.format == format)
            {
                if (std::chrono::duration_cast<std::chrono::milliseconds>(now - kv.second.lastSeen).count() < 500)
                    ++active;
            }
        }
        return active >= 1;
    }

    int CountActiveTextures(uint32_t width, uint32_t height, DXGI_FORMAT format, ID3D11Texture2D* excludeTex,
        std::chrono::steady_clock::time_point now)
    {
        int active = 0;
        for (const auto& kv : g_candidates)
        {
            if (kv.first == excludeTex)
                continue;
            if (kv.second.width == width && kv.second.height == height && kv.second.format == format &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - kv.second.lastSeen).count() < 500)
                ++active;
        }
        return active;
    }

    // Pick the most eye-like active shape: at least two live textures, observed
    // alternating in draw calls, preferring non-BGRA (game eyes) and larger area.
    bool BestActivePair(std::chrono::steady_clock::time_point now, EyeKey& bestKey)
    {
        bool found = false;
        for (const auto& kv : g_candidates)
        {
            const TrackedTexture& t = kv.second;
            if (std::chrono::duration_cast<std::chrono::milliseconds>(now - t.lastSeen).count() >= 500)
                continue;
            const EyeKey key{ t.width, t.height, t.format };
            if (CountActiveTextures(key.width, key.height, key.format, nullptr, now) < 2)
                continue;
            if (!HasDrawnEvidence(key, now))
                continue;
            if (!found || IsBetterPair(key, bestKey, now))
            {
                bestKey = key;
                found = true;
            }
        }
        return found;
    }

    void EnsureMemoryMappedFile()
    {
        if (g_mmfView)
            return;

        g_mmfHandle = CreateFileMappingW(
            INVALID_HANDLE_VALUE,
            nullptr,
            PAGE_READWRITE,
            0,
            sizeof(SharedEyeHeader),
            VMT_MMF_NAME);

        if (g_mmfHandle)
        {
            g_mmfView = static_cast<SharedEyeHeader*>(
                MapViewOfFile(g_mmfHandle, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedEyeHeader)));
            if (g_mmfView)
            {
                ZeroMemory(g_mmfView, sizeof(SharedEyeHeader));
                g_mmfView->magic = VMT_MAGIC;
                g_mmfView->version = VMT_VERSION;
                g_mmfView->compositorPid = GetCurrentProcessId();
                LogMsg("MMF created successfully (PID=%u)", g_mmfView->compositorPid);
            }
            else
            {
                LogMsg("MapViewOfFile failed: %u", GetLastError());
            }
        }
        else
        {
            LogMsg("CreateFileMappingW failed: %u", GetLastError());
        }
    }

    // Publish the full slot table with a seqlock so the reader never sees a
    // half-updated handle list while the pair is changing.
    void PublishEyeSlots()
    {
        if (!g_mmfView)
            return;

        const uint32_t seq = g_mmfView->sequence;
        g_mmfView->sequence = seq + 1; // odd: update in progress
        std::atomic_thread_fence(std::memory_order_release);

        g_mmfView->magic = VMT_MAGIC;
        g_mmfView->version = VMT_VERSION;
        g_mmfView->compositorPid = GetCurrentProcessId();
        g_mmfView->frameIndex = g_frameIndex.load(std::memory_order_relaxed);
        g_mmfView->width = g_eyeWidth;
        g_mmfView->height = g_eyeHeight;
        g_mmfView->dxgiFormat = static_cast<uint32_t>(g_eyeFormat);
        g_mmfView->leftHandle = g_publishedLeft[0];
        g_mmfView->rightHandle = g_publishedRight[0];
        g_mmfView->slotCount = g_publishedSlots;
        for (uint32_t i = 0; i < VMT_MAX_EYE_SLOTS; ++i)
        {
            g_mmfView->leftHandles[i] = g_publishedLeft[i];
            g_mmfView->rightHandles[i] = g_publishedRight[i];
        }

        std::atomic_thread_fence(std::memory_order_release);
        g_mmfView->sequence = seq + 2; // even: stable
    }

    void ClearPublishedSlots()
    {
        for (uint32_t i = 0; i < VMT_MAX_EYE_SLOTS; ++i)
        {
            g_publishedLeft[i] = 0;
            g_publishedRight[i] = 0;
        }
        g_publishedSlots = 0;
    }

    uint32_t ComputeUsedSlots()
    {
        uint32_t used = 0;
        for (uint32_t i = 0; i < VMT_MAX_EYE_SLOTS; ++i)
        {
            if (g_publishedLeft[i] != 0 || g_publishedRight[i] != 0)
                used = i + 1;
        }
        return used;
    }

    void ResetSelection(bool publish)
    {
        g_eyeWidth = 0;
        g_eyeHeight = 0;
        g_eyeFormat = DXGI_FORMAT_UNKNOWN;
        g_lastLockedEyeSeen = {};
        g_hasPendingPair = false;
        g_lastEyeDrawTime = {};
        g_lastEyeDrawEye = -1;
        ClearPublishedSlots();
        for (auto& kv : g_candidates)
        {
            kv.second.eye = -1;
            kv.second.slot = -1;
        }
        if (publish)
            PublishEyeSlots();
    }

    bool QuerySharedHandle(ID3D11Texture2D* tex, uint64_t& handleOut)
    {
        handleOut = 0;
        IDXGIResource* dxgiRes = nullptr;
        if (FAILED(tex->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(&dxgiRes))) || !dxgiRes)
            return false;
        HANDLE handle = nullptr;
        HRESULT hr = dxgiRes->GetSharedHandle(&handle);
        dxgiRes->Release();
        if (FAILED(hr) || !handle)
            return false;
        handleOut = reinterpret_cast<uint64_t>(handle);
        return true;
    }

    bool EnsureSharedHandle(TrackedTexture& tracked, ID3D11Texture2D* tex)
    {
        if (tracked.sharedHandle != 0)
            return true;
        return QuerySharedHandle(tex, tracked.sharedHandle);
    }

    void UnpublishSlotFor(TrackedTexture& tracked)
    {
        if (tracked.eye < 0 || tracked.slot < 0 || tracked.slot >= static_cast<int>(VMT_MAX_EYE_SLOTS))
            return;
        uint64_t& dst = (tracked.eye == 0) ? g_publishedLeft[tracked.slot] : g_publishedRight[tracked.slot];
        if (dst == tracked.sharedHandle)
        {
            dst = 0;
            g_publishedSlots = ComputeUsedSlots();
            PublishEyeSlots();
        }
    }

    // Called for every candidate texture seen in a shader-resource binding or copy.
    // Handles discovery, shared-handle refresh, stale-entry cleanup and pair locking.
    // Returns true for any tracked legacy-shared candidate so the draw hook can
    // classify the textures of the locked stereo pair.
    bool ProcessCandidateTexture(ID3D11DeviceContext* pContext, ID3D11Texture2D* tex, const char* sourceTag)
    {
        (void)pContext;
        if (!tex)
            return false;

        D3D11_TEXTURE2D_DESC desc{};
        tex->GetDesc(&desc);

        const auto now = std::chrono::steady_clock::now();
        std::lock_guard<std::mutex> lock(g_mutex);

        const bool isCandidate = IsCandidateEyeDesc(desc) && IsLegacySharedResource(desc);

        auto it = g_candidates.find(tex);
        if (it != g_candidates.end())
        {
            const bool sameShape = it->second.width == desc.Width &&
                it->second.height == desc.Height && it->second.format == desc.Format;
            if (!isCandidate || !sameShape)
            {
                UnpublishSlotFor(it->second);
                g_candidates.erase(it);
                it = g_candidates.end();
            }
            else
            {
                // Refresh the handle so a destroyed texture address reused by a new
                // shared resource (e.g. after a game restart) is detected.
                uint64_t currentHandle = 0;
                if (!QuerySharedHandle(tex, currentHandle))
                {
                    UnpublishSlotFor(it->second);
                    g_candidates.erase(it);
                    return false;
                }
                if (currentHandle != it->second.sharedHandle)
                {
                    UnpublishSlotFor(it->second);
                    const bool wasEyeShape = g_eyeWidth != 0 && it->second.width == g_eyeWidth &&
                        it->second.height == g_eyeHeight && it->second.format == g_eyeFormat;
                    it->second.sharedHandle = currentHandle;
                    it->second.eye = -1;
                    it->second.slot = -1;
                    if (wasEyeShape)
                        LogMsg("Shared eye texture handle changed at %p: 0x%llX",
                            tex, (unsigned long long)currentHandle);
                }
                it->second.lastSeen = now;
            }
        }

        if (it == g_candidates.end())
        {
            if (!isCandidate)
                return false;

            uint64_t handle = 0;
            if (!QuerySharedHandle(tex, handle))
                return false;

            TrackedTexture tracked;
            tracked.width = desc.Width;
            tracked.height = desc.Height;
            tracked.format = desc.Format;
            tracked.lastSeen = now;
            tracked.sharedHandle = handle;
            it = g_candidates.emplace(tex, tracked).first;
            if (g_loggedShapes.size() > 512)
                g_loggedShapes.clear();
            const bool firstOfShape = g_loggedShapes
                .insert(ShapeKey(desc.Width, desc.Height, desc.Format)).second;
            const bool matchesLockedShape = g_eyeWidth != 0 && desc.Width == g_eyeWidth &&
                desc.Height == g_eyeHeight && desc.Format == g_eyeFormat;
            // Log every buffer of the active eye pair, but each other resolution only once.
            // Overlay/dashboard surfaces churn constantly and would otherwise flood the log.
            if (matchesLockedShape || (g_eyeWidth == 0 && firstOfShape))
            {
                LogMsg("Tracking shared surface (%s): %ux%u fmt=%u misc=0x%X handle=0x%llX",
                    sourceTag, desc.Width, desc.Height, (uint32_t)desc.Format, desc.MiscFlags,
                    (unsigned long long)handle);
            }
        }

        // Drop textures the compositor no longer binds so stale handles leave the
        // published slot table and their slot indices can be reused.
        if (std::chrono::duration_cast<std::chrono::milliseconds>(now - g_lastCleanup).count() >= 250)
        {
            g_lastCleanup = now;
            bool changed = false;
            for (auto ci = g_candidates.begin(); ci != g_candidates.end();)
            {
                if (std::chrono::duration_cast<std::chrono::milliseconds>(now - ci->second.lastSeen).count() > 750)
                {
                    TrackedTexture& stale = ci->second;
                    if (stale.eye >= 0 && stale.slot >= 0 && stale.slot < static_cast<int>(VMT_MAX_EYE_SLOTS))
                    {
                        uint64_t& dst = (stale.eye == 0) ? g_publishedLeft[stale.slot] : g_publishedRight[stale.slot];
                        if (dst == stale.sharedHandle)
                        {
                            dst = 0;
                            changed = true;
                        }
                    }
                    ci = g_candidates.erase(ci);
                }
                else
                {
                    ++ci;
                }
            }
            if (changed)
            {
                g_publishedSlots = ComputeUsedSlots();
                PublishEyeSlots();
            }
        }

        const EyeKey key{ desc.Width, desc.Height, desc.Format };
        if (g_eyeWidth == 0 || g_eyeHeight == 0 || g_eyeFormat == DXGI_FORMAT_UNKNOWN)
        {
            // Require a real drawn stereo pair and let it persist briefly before locking.
            // This stops a transient overlay/dashboard surface pair from locking at startup
            // before the VR application's own eye textures have been seen.
            if (!HasActiveStereoPairFor(key.width, key.height, key.format, tex, now) ||
                !HasDrawnEvidence(key, now))
                return true;

            EyeKey best{};
            if (!BestActivePair(now, best) || !SameKey(key, best))
                return true;

            if (!g_hasPendingPair || !SameKey(g_pendingPair, key))
            {
                g_hasPendingPair = true;
                g_pendingPair = key;
                g_pendingPairSince = now;
                g_pendingPairLastSeen = now;
                return true;
            }
            g_pendingPairLastSeen = now;
            if (std::chrono::duration_cast<std::chrono::milliseconds>(now - g_pendingPairSince).count() < 300)
                return true;

            g_hasPendingPair = false;
            g_eyeWidth = desc.Width;
            g_eyeHeight = desc.Height;
            g_eyeFormat = desc.Format;
            g_lastLockedEyeSeen = now;
            ClearPublishedSlots();
            PublishEyeSlots();
            LogMsg("Locked stereo pair %ux%u fmt=%u", g_eyeWidth, g_eyeHeight, (uint32_t)g_eyeFormat);
            return true;
        }

        const EyeKey locked{ g_eyeWidth, g_eyeHeight, g_eyeFormat };
        if (!SameKey(key, locked))
        {
            // Only switch resolution if the new candidate is actually a drawn stereo pair.
            if (!HasActiveStereoPairFor(key.width, key.height, key.format, tex, now) ||
                !HasDrawnEvidence(key, now))
                return true;

            const auto idleMs = std::chrono::duration_cast<std::chrono::milliseconds>(now - g_lastLockedEyeSeen).count();
            const bool better = IsBetterPair(key, locked, now);
            if (idleMs < 1500)
            {
                if (!better)
                    return true;

                const bool sustained = g_hasPendingPair && SameKey(g_pendingPair, key) &&
                    std::chrono::duration_cast<std::chrono::milliseconds>(now - g_pendingPairLastSeen).count() < 250;
                if (!sustained)
                {
                    g_hasPendingPair = true;
                    g_pendingPair = key;
                    g_pendingPairSince = now;
                    g_pendingPairLastSeen = now;
                    return true;
                }
                g_pendingPairLastSeen = now;
                if (std::chrono::duration_cast<std::chrono::milliseconds>(now - g_pendingPairSince).count() < 250)
                    return true;

                LogMsg("Switching to better stereo pair %ux%u fmt=%u", key.width, key.height, (uint32_t)key.format);
            }
            else
            {
                LogMsg("Switching to active stereo pair %ux%u fmt=%u (previous pair idle)",
                    key.width, key.height, (uint32_t)key.format);
            }
            g_hasPendingPair = false;
            ResetSelection(true);
            g_eyeWidth = desc.Width;
            g_eyeHeight = desc.Height;
            g_eyeFormat = desc.Format;
            g_lastLockedEyeSeen = now;
            ClearPublishedSlots();
            PublishEyeSlots();
            LogMsg("Locked stereo pair %ux%u fmt=%u", g_eyeWidth, g_eyeHeight, (uint32_t)g_eyeFormat);
            return true;
        }

        g_hasPendingPair = false;
        g_lastLockedEyeSeen = now;
        return true;
    }

    // Records which texture shapes participate in draws and, crucially, whether two
    // different textures of the same shape are used as a left/right pair (either both
    // bound in one draw or bound in consecutive draws a few milliseconds apart).
    void RecordDrawnShapes(ID3D11Texture2D* const* textures, int count,
        std::chrono::steady_clock::time_point now)
    {
        if (g_drawnShapes.size() > 64)
        {
            g_drawnShapes.erase(
                std::remove_if(g_drawnShapes.begin(), g_drawnShapes.end(),
                    [&](const DrawnShapeInfo& s)
                    {
                        return std::chrono::duration_cast<std::chrono::milliseconds>(now - s.lastDraw).count() > 2000;
                    }),
                g_drawnShapes.end());
        }

        for (int i = 0; i < count; ++i)
        {
            auto it = g_candidates.find(textures[i]);
            if (it == g_candidates.end())
                continue;
            const uint32_t w = it->second.width;
            const uint32_t h = it->second.height;
            const DXGI_FORMAT f = it->second.format;

            DrawnShapeInfo* shape = nullptr;
            for (auto& s : g_drawnShapes)
            {
                if (s.width == w && s.height == h && s.format == f) { shape = &s; break; }
            }
            if (!shape)
            {
                if (g_drawnShapes.size() >= 64)
                    continue;
                g_drawnShapes.push_back(DrawnShapeInfo{});
                shape = &g_drawnShapes.back();
                shape->width = w;
                shape->height = h;
                shape->format = f;
            }

            bool pairThisDraw = false;
            for (int j = 0; j < i; ++j)
            {
                auto other = g_candidates.find(textures[j]);
                if (other != g_candidates.end() && other->second.width == w &&
                    other->second.height == h && other->second.format == f)
                {
                    pairThisDraw = true;
                    break;
                }
            }
            const bool alternated = shape->lastTexture != nullptr &&
                shape->lastTexture != textures[i] &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - shape->lastDraw).count() < 8;

            if (pairThisDraw || alternated)
                shape->lastPair = now;

            shape->lastTexture = textures[i];
            shape->lastDraw = now;
        }
    }

    // Called from Draw* hooks. Uses the shadow SRV binding to classify all eye
    // textures bound to this draw as one eye and assign persistent slots.
    void CheckEyeDraw()
    {
        if (!g_running || !demand.active() || !tl_eyePending)
            return;
        tl_eyePending = false;

        ID3D11Texture2D* local[kMaxTrackedSrvSlots]{};
        int localCount = 0;
        for (UINT i = 0; i < kMaxTrackedSrvSlots; ++i)
        {
            ID3D11Texture2D* t = tl_eyeTex[i];
            if (!t)
                continue;
            bool dup = false;
            for (int j = 0; j < localCount; ++j)
            {
                if (local[j] == t) { dup = true; break; }
            }
            if (!dup)
                local[localCount++] = t;
        }
        if (localCount == 0)
            return;

        const auto now = std::chrono::steady_clock::now();
        std::lock_guard<std::mutex> lock(g_mutex);

        RecordDrawnShapes(local, localCount, now);

        if (g_eyeWidth == 0 || g_eyeHeight == 0 || g_eyeFormat == DXGI_FORMAT_UNKNOWN)
            return;

        // Keep only textures that still belong to the locked pair.
        ID3D11Texture2D* eyeTex[kMaxTrackedSrvSlots]{};
        int eyeCount = 0;
        for (int i = 0; i < localCount; ++i)
        {
            auto it = g_candidates.find(local[i]);
            if (it == g_candidates.end())
                continue;
            if (it->second.width != g_eyeWidth || it->second.height != g_eyeHeight ||
                it->second.format != g_eyeFormat)
                continue;
            if (it->second.sharedHandle == 0)
                continue;
            eyeTex[eyeCount++] = local[i];
        }
        if (eyeCount == 0)
            return;

        // If any texture in this draw was already classified, all textures in the
        // same draw belong to that eye. Otherwise the first eye draw in a frame is
        // the left eye and the second is the right eye.
        int eye = -1;
        for (int i = 0; i < eyeCount; ++i)
        {
            auto it = g_candidates.find(eyeTex[i]);
            if (it != g_candidates.end() && it->second.eye >= 0)
            {
                eye = it->second.eye;
                break;
            }
        }
        if (eye < 0)
        {
            const bool sameFrame = g_lastEyeDrawTime.time_since_epoch().count() != 0 &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - g_lastEyeDrawTime).count() < 4;
            if (sameFrame && g_lastEyeDrawEye >= 0)
            {
                eye = 1 - g_lastEyeDrawEye;
            }
            else
            {
                // Startup / resolution change: assign to whichever eye has no group yet.
                bool has0 = false, has1 = false;
                for (const auto& kv : g_candidates)
                {
                    if (kv.second.width != g_eyeWidth || kv.second.height != g_eyeHeight ||
                        kv.second.format != g_eyeFormat)
                        continue;
                    if (kv.second.eye == 0) has0 = true;
                    else if (kv.second.eye == 1) has1 = true;
                }
                eye = (has0 && !has1) ? 1 : 0;
            }
        }

        bool changed = false;
        for (int i = 0; i < eyeCount; ++i)
        {
            auto it = g_candidates.find(eyeTex[i]);
            if (it == g_candidates.end())
                continue;
            TrackedTexture& t = it->second;
            if (t.eye == eye && t.slot >= 0 && t.slot < static_cast<int>(VMT_MAX_EYE_SLOTS))
            {
                uint64_t& dst = (eye == 0) ? g_publishedLeft[t.slot] : g_publishedRight[t.slot];
                if (dst != t.sharedHandle)
                {
                    dst = t.sharedHandle;
                    changed = true;
                }
                continue;
            }

            // Assign a persistent slot number to this texture for its eye.
            int slot = -1;
            for (int s = 0; s < static_cast<int>(VMT_MAX_EYE_SLOTS); ++s)
            {
                const uint64_t handleAtSlot = (eye == 0) ? g_publishedLeft[s] : g_publishedRight[s];
                if (handleAtSlot == t.sharedHandle)
                {
                    slot = s;
                    break;
                }
            }
            if (slot < 0)
            {
                for (int s = 0; s < static_cast<int>(VMT_MAX_EYE_SLOTS); ++s)
                {
                    const uint64_t handleAtSlot = (eye == 0) ? g_publishedLeft[s] : g_publishedRight[s];
                    if (handleAtSlot == 0)
                    {
                        slot = s;
                        break;
                    }
                }
            }
            if (slot < 0)
                slot = static_cast<int>(VMT_MAX_EYE_SLOTS - 1);

            if (t.eye >= 0 && t.slot >= 0 && t.slot < static_cast<int>(VMT_MAX_EYE_SLOTS) &&
                (t.eye != eye || t.slot != slot))
            {
                uint64_t& oldDst = (t.eye == 0) ? g_publishedLeft[t.slot] : g_publishedRight[t.slot];
                if (oldDst == t.sharedHandle)
                {
                    oldDst = 0;
                    changed = true;
                }
            }

            // If an overflowing slot belonged to another texture, detach its metadata.
            for (auto& kv : g_candidates)
            {
                TrackedTexture& other = kv.second;
                if (&other != &t && other.eye == eye && other.slot == slot && other.sharedHandle != t.sharedHandle)
                {
                    other.eye = -1;
                    other.slot = -1;
                }
            }

            t.eye = eye;
            t.slot = slot;
            uint64_t& dst = (eye == 0) ? g_publishedLeft[slot] : g_publishedRight[slot];
            if (dst != t.sharedHandle)
            {
                dst = t.sharedHandle;
                changed = true;
            }
        }

        const uint32_t used = ComputeUsedSlots();
        bool slotsChanged = false;
        if (used != g_publishedSlots)
        {
            slotsChanged = true;
            g_publishedSlots = used;
            changed = true;
        }

        g_lastEyeDrawTime = now;
        g_lastEyeDrawEye = eye;
        g_frameIndex.fetch_add(1, std::memory_order_relaxed);
        if (changed)
        {
            if (slotsChanged ||
                std::chrono::duration_cast<std::chrono::milliseconds>(now - g_lastPublishLog).count() >= 2000)
            {
                g_lastPublishLog = now;
                LogMsg("Published stereo slots=%u (%ux%u fmt=%u) L0=0x%llX R0=0x%llX",
                    g_publishedSlots, g_eyeWidth, g_eyeHeight, (uint32_t)g_eyeFormat,
                    (unsigned long long)g_publishedLeft[0], (unsigned long long)g_publishedRight[0]);
            }
            PublishEyeSlots();
        }
    }

    void RegisterCandidateResource(REFIID iid, void* resource)
    {
        if (!resource)
            return;

        ID3D11Texture2D* tex = nullptr;
        if (iid == __uuidof(ID3D11Texture2D))
        {
            tex = static_cast<ID3D11Texture2D*>(resource);
            tex->AddRef();
        }
        else
        {
            IUnknown* unk = static_cast<IUnknown*>(resource);
            if (FAILED(unk->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex))))
                return;
        }

        D3D11_TEXTURE2D_DESC desc{};
        tex->GetDesc(&desc);
        if (IsCandidateEyeDesc(desc) && IsLegacySharedResource(desc))
            ProcessCandidateTexture(nullptr, tex, "Open");
        tex->Release();
    }

    HRESULT STDMETHODCALLTYPE Hooked_OpenSharedResource(
        ID3D11Device* pDevice, HANDLE hResource, REFIID ReturnedInterface, void** ppResource)
    {
        HRESULT hr = g_origOpenSharedResource(pDevice, hResource, ReturnedInterface, ppResource);
        if (SUCCEEDED(hr) && ppResource && *ppResource)
            RegisterCandidateResource(ReturnedInterface, *ppResource);
        return hr;
    }

    HRESULT STDMETHODCALLTYPE Hooked_OpenSharedResource1(
        ID3D11Device1* pDevice, HANDLE hResource, REFIID ReturnedInterface, void** ppResource)
    {
        HRESULT hr = g_origOpenSharedResource1(pDevice, hResource, ReturnedInterface, ppResource);
        if (SUCCEEDED(hr) && ppResource && *ppResource)
            RegisterCandidateResource(ReturnedInterface, *ppResource);
        return hr;
    }

    void ScanShaderResourceViews(ID3D11DeviceContext* pContext, UINT StartSlot, UINT NumViews,
        ID3D11ShaderResourceView* const* ppShaderResourceViews, const char* tag, bool trackSlots)
    {
        if (!demand.active()) {tl_eyePending=false; return;}
        if (!g_running || !ppShaderResourceViews || NumViews == 0)
        {
            if (trackSlots && StartSlot < kMaxTrackedSrvSlots)
            {
                const UINT end = (NumViews > 0 && StartSlot + NumViews <= kMaxTrackedSrvSlots)
                    ? StartSlot + NumViews : kMaxTrackedSrvSlots;
                for (UINT s = StartSlot; s < end; ++s)
                    tl_eyeTex[s] = nullptr;
            }
            return;
        }

        // Bound textures that are not the shared eye pair only need to be looked at
        // occasionally. Caching the negative lookup avoids querying every material
        // texture in the compositor's draw calls on every frame.
        thread_local std::unordered_map<ID3D11ShaderResourceView*, std::chrono::steady_clock::time_point> negativeSrvCache;
        const auto cacheNow = std::chrono::steady_clock::now();

        for (UINT i = 0; i < NumViews; ++i)
        {
            const UINT slot = StartSlot + i;
            const bool canTrack = trackSlots && slot < kMaxTrackedSrvSlots;
            ID3D11ShaderResourceView* srv = ppShaderResourceViews[i];
            if (!srv)
            {
                if (canTrack) tl_eyeTex[slot] = nullptr;
                continue;
            }

            auto cached = negativeSrvCache.find(srv);
            if (cached != negativeSrvCache.end())
            {
                if (std::chrono::duration_cast<std::chrono::milliseconds>(cacheNow - cached->second).count() < 150)
                {
                    if (canTrack) tl_eyeTex[slot] = nullptr;
                    continue;
                }
                negativeSrvCache.erase(cached);
            }

            ID3D11Resource* res = nullptr;
            srv->GetResource(&res);
            if (!res)
            {
                if (canTrack) tl_eyeTex[slot] = nullptr;
                continue;
            }

            bool trackedCandidate = false;
            ID3D11Texture2D* tex = nullptr;
            if (SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex))) && tex)
            {
                trackedCandidate = ProcessCandidateTexture(pContext, tex, tag);
                if (canTrack)
                {
                    tl_eyeTex[slot] = trackedCandidate ? tex : nullptr;
                    if (trackedCandidate) tl_eyePending = true;
                }
                tex->Release();
            }
            else if (canTrack)
            {
                tl_eyeTex[slot] = nullptr;
            }
            res->Release();

            if (!trackedCandidate)
            {
                if (negativeSrvCache.size() >= 4096)
                    negativeSrvCache.clear();
                negativeSrvCache[srv] = cacheNow;
            }
        }
    }

    void STDMETHODCALLTYPE Hooked_PSSetShaderResources(
        ID3D11DeviceContext* pContext, UINT StartSlot, UINT NumViews, ID3D11ShaderResourceView* const* ppShaderResourceViews)
    {
        g_origPSSetShaderResources(pContext, StartSlot, NumViews, ppShaderResourceViews);
        ScanShaderResourceViews(pContext, StartSlot, NumViews, ppShaderResourceViews, "PS", true);
    }

    void STDMETHODCALLTYPE Hooked_CSSetShaderResources(
        ID3D11DeviceContext* pContext, UINT StartSlot, UINT NumViews, ID3D11ShaderResourceView* const* ppShaderResourceViews)
    {
        g_origCSSetShaderResources(pContext, StartSlot, NumViews, ppShaderResourceViews);
        ScanShaderResourceViews(pContext, StartSlot, NumViews, ppShaderResourceViews, "CS", false);
    }

    void STDMETHODCALLTYPE Hooked_CopyResource(
        ID3D11DeviceContext* pContext, ID3D11Resource* pDstResource, ID3D11Resource* pSrcResource)
    {
        if (g_running && demand.active() && pSrcResource)
        {
            ID3D11Texture2D* tex = nullptr;
            if (SUCCEEDED(pSrcResource->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex))) && tex)
            {
                ProcessCandidateTexture(pContext, tex, "Copy");
                tex->Release();
            }
        }
        g_origCopyResource(pContext, pDstResource, pSrcResource);
    }

    void STDMETHODCALLTYPE Hooked_CopySubresourceRegion(
        ID3D11DeviceContext* pContext, ID3D11Resource* pDstResource, UINT DstSubresource, UINT DstX, UINT DstY, UINT DstZ,
        ID3D11Resource* pSrcResource, UINT SrcSubresource, const D3D11_BOX* pSrcBox)
    {
        if (g_running && demand.active() && pSrcResource)
        {
            ID3D11Texture2D* tex = nullptr;
            if (SUCCEEDED(pSrcResource->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex))) && tex)
            {
                ProcessCandidateTexture(pContext, tex, "CopySub");
                tex->Release();
            }
        }
        g_origCopySubresourceRegion(pContext, pDstResource, DstSubresource, DstX, DstY, DstZ, pSrcResource, SrcSubresource, pSrcBox);
    }

    void STDMETHODCALLTYPE Hooked_DrawIndexed(ID3D11DeviceContext* pContext, UINT IndexCount, UINT StartIndexLocation, INT BaseVertexLocation)
    {
        CheckEyeDraw();
        g_origDrawIndexed(pContext, IndexCount, StartIndexLocation, BaseVertexLocation);
    }

    void STDMETHODCALLTYPE Hooked_Draw(ID3D11DeviceContext* pContext, UINT VertexCount, UINT StartVertexLocation)
    {
        CheckEyeDraw();
        g_origDraw(pContext, VertexCount, StartVertexLocation);
    }

    void STDMETHODCALLTYPE Hooked_DrawIndexedInstanced(ID3D11DeviceContext* pContext, UINT IndexCountPerInstance,
        UINT InstanceCount, UINT StartIndexLocation, INT BaseVertexLocation, UINT StartInstanceLocation)
    {
        CheckEyeDraw();
        g_origDrawIndexedInstanced(pContext, IndexCountPerInstance, InstanceCount, StartIndexLocation, BaseVertexLocation, StartInstanceLocation);
    }

    void STDMETHODCALLTYPE Hooked_DrawInstanced(ID3D11DeviceContext* pContext, UINT VertexCountPerInstance,
        UINT InstanceCount, UINT StartVertexLocation, UINT StartInstanceLocation)
    {
        CheckEyeDraw();
        g_origDrawInstanced(pContext, VertexCountPerInstance, InstanceCount, StartVertexLocation, StartInstanceLocation);
    }

    void CreateAndLogHook(const char* name, void* target, void* detour, void** orig)
    {
        if (!target || !g_hookedTargets.insert(target).second)
            return;

        void* dummyOrig = nullptr;
        MH_STATUS st = MH_CreateHook(target, detour, *orig ? &dummyOrig : orig);
        if (st != MH_OK)
            LogMsg("MH_CreateHook(%s @ %p) failed: %d (%s)", name, target, (int)st, MH_StatusToString(st));
        else
            LogMsg("MH_CreateHook(%s @ %p) OK", name, target);
    }

    void HookContextVtable(const char* label, ID3D11DeviceContext* ctx)
    {
        if (!ctx) return;
        void** vtable = *reinterpret_cast<void***>(ctx);
        LogMsg("Hooking %s vtable=%p PS=%p CS=%p Copy=%p CopySub=%p",
            label, vtable, vtable[8], vtable[67], vtable[47], vtable[46]);

        CreateAndLogHook("PSSetShaderResources", vtable[8], reinterpret_cast<void*>(&Hooked_PSSetShaderResources),
            reinterpret_cast<void**>(&g_origPSSetShaderResources));
        CreateAndLogHook("CopySubresourceRegion", vtable[46], reinterpret_cast<void*>(&Hooked_CopySubresourceRegion),
            reinterpret_cast<void**>(&g_origCopySubresourceRegion));
        CreateAndLogHook("CopyResource", vtable[47], reinterpret_cast<void*>(&Hooked_CopyResource),
            reinterpret_cast<void**>(&g_origCopyResource));
        CreateAndLogHook("CSSetShaderResources", vtable[67], reinterpret_cast<void*>(&Hooked_CSSetShaderResources),
            reinterpret_cast<void**>(&g_origCSSetShaderResources));
        CreateAndLogHook("DrawIndexed", vtable[12], reinterpret_cast<void*>(&Hooked_DrawIndexed),
            reinterpret_cast<void**>(&g_origDrawIndexed));
        CreateAndLogHook("Draw", vtable[13], reinterpret_cast<void*>(&Hooked_Draw),
            reinterpret_cast<void**>(&g_origDraw));
        CreateAndLogHook("DrawIndexedInstanced", vtable[20], reinterpret_cast<void*>(&Hooked_DrawIndexedInstanced),
            reinterpret_cast<void**>(&g_origDrawIndexedInstanced));
        CreateAndLogHook("DrawInstanced", vtable[21], reinterpret_cast<void*>(&Hooked_DrawInstanced),
            reinterpret_cast<void**>(&g_origDrawInstanced));
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        demand.init(0);
        // Loading VMTHook.dll twice from different paths creates two independent copies in the
        // process. Only one of them may hook D3D11 and own the shared-memory section.
        wchar_t mutexName[64]{};
        swprintf_s(mutexName, L"Local\\VMT_Hook_Instance_%u", GetCurrentProcessId());
        HANDLE instanceMutex = CreateMutexW(nullptr, TRUE, mutexName);
        if (instanceMutex && GetLastError() == ERROR_ALREADY_EXISTS)
        {
            LogMsg("VMTHook already active in PID %u; duplicate load skipped", GetCurrentProcessId());
            CloseHandle(instanceMutex);
            return 0;
        }
        g_instanceMutex = instanceMutex;
        g_active = true;

        LogMsg("VMTHook attached to PID %u", GetCurrentProcessId());
        EnsureMemoryMappedFile();

        MH_STATUS mhInit = MH_Initialize();
        if (mhInit != MH_OK)
        {
            LogMsg("MH_Initialize failed: %d", (int)mhInit);
            return 1;
        }

        D3D_FEATURE_LEVEL featureLevel = D3D_FEATURE_LEVEL_11_0;
        ID3D11Device* devMT = nullptr;
        ID3D11DeviceContext* ctxMT = nullptr;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
            &featureLevel, 1, D3D11_SDK_VERSION, &devMT, nullptr, &ctxMT);

        if (SUCCEEDED(hr) && devMT && ctxMT)
        {
            void** devVtable = *reinterpret_cast<void***>(devMT);
            CreateAndLogHook("OpenSharedResource", devVtable[28], reinterpret_cast<void*>(&Hooked_OpenSharedResource),
                reinterpret_cast<void**>(&g_origOpenSharedResource));

            ID3D11Device1* dev1 = nullptr;
            if (SUCCEEDED(devMT->QueryInterface(__uuidof(ID3D11Device1), reinterpret_cast<void**>(&dev1))) && dev1)
            {
                void** dev1Vtable = *reinterpret_cast<void***>(dev1);
                CreateAndLogHook("OpenSharedResource1", dev1Vtable[46], reinterpret_cast<void*>(&Hooked_OpenSharedResource1),
                    reinterpret_cast<void**>(&g_origOpenSharedResource1));
                dev1->Release();
            }

            HookContextVtable("MT", ctxMT);

            ID3D11DeviceContext* ctxDef = nullptr;
            if (SUCCEEDED(devMT->CreateDeferredContext(0, &ctxDef)) && ctxDef)
            {
                HookContextVtable("Deferred", ctxDef);
                ctxDef->Release();
            }
        }
        else
        {
            LogMsg("D3D11CreateDevice(MT) failed: 0x%08X", (uint32_t)hr);
        }

        if (ctxMT) ctxMT->Release();
        if (devMT) devMT->Release();

        ID3D11Device* devST = nullptr;
        ID3D11DeviceContext* ctxST = nullptr;
        if (SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_SINGLETHREADED,
            &featureLevel, 1, D3D11_SDK_VERSION, &devST, nullptr, &ctxST)) && devST && ctxST)
        {
            HookContextVtable("ST", ctxST);
        }
        if (ctxST) ctxST->Release();
        if (devST) devST->Release();

        MH_STATUS mhEn = MH_EnableHook(MH_ALL_HOOKS);
        LogMsg("D3D11 hooks enabled (status=%d %s)", (int)mhEn, MH_StatusToString(mhEn));
        return 0;
    }
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
        HANDLE hThread = CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr);
        if (hThread) CloseHandle(hThread);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        if (!g_active.exchange(false))
            return TRUE;

        g_running = false;
        MH_DisableHook(MH_ALL_HOOKS);
        MH_Uninitialize();

        std::lock_guard<std::mutex> lock(g_mutex);
        ResetSelection(true);
        if (g_mmfView)
        {
            UnmapViewOfFile(g_mmfView);
            g_mmfView = nullptr;
        }
        if (g_mmfHandle)
        {
            CloseHandle(g_mmfHandle);
            g_mmfHandle = nullptr;
        }
        if (g_instanceMutex)
        {
            CloseHandle(g_instanceMutex);
            g_instanceMutex = nullptr;
        }
    }
    return TRUE;
}
