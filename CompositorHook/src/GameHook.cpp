// GameCaptureHook.dll: generic D3D11 game-process capture hook.
//
// Probe stage: injected into a game process (e.g. acs.exe), it observes D3D11
// render-target/depth-stencil bindings, clears, and copies to discover the
// game's stereo eye targets, their depth buffers, and which color textures are
// shared to the VR compositor. Capture/sharing is added once the target shapes
// and per-frame sequence are validated in the live game.

#include <windows.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <MinHook.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "SharedGameHeader.h"

#include "CaptureDemand.h"
namespace
{
    using Clock = std::chrono::steady_clock;

    static constexpr uint32_t kLargeDim = 512;
    static constexpr uint32_t kMaxSeqLog = 2500;
    static constexpr uint32_t kMaxPairLog = 600;
    static constexpr uint32_t kTraceMinDim = 1000;
    static constexpr uint32_t kTraceCap = 2000;
    static constexpr double kTraceDuration = 6.0;

    struct TexMeta
    {
        uint32_t width = 0, height = 0;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
        UINT miscFlags = 0;
        UINT bindFlags = 0;
        UINT usage = 0;
        UINT mipLevels = 0;
        UINT arraySize = 0;
        UINT samples = 0;
        uint64_t sharedHandle = 0;
    };

    struct CtxState
    {
        ID3D11Texture2D* color = nullptr;  // AddRef'd
        ID3D11Texture2D* depth = nullptr;  // AddRef'd
        uint32_t colorW = 0, colorH = 0;
        DXGI_FORMAT colorFmt = DXGI_FORMAT_UNKNOWN;
        uint32_t depthW = 0, depthH = 0;
        DXGI_FORMAT depthFmt = DXGI_FORMAT_UNKNOWN;
    };

    struct DepthInfo
    {
        uint32_t width = 0, height = 0;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
        uint64_t sharedHandle = 0;
        UINT miscFlags = 0;
        DXGI_FORMAT dsvFormat = DXGI_FORMAT_UNKNOWN;
        float firstClear = -1.0f;
        float lastClear = -1.0f;
        float minClear = -1.0f;
        float maxClear = -1.0f;
        uint32_t clearCount = 0;
        uint32_t clearEventsLogged = 0;
        double lastLogTime = -1.0;
    };

    struct PairInfo
    {
        void* colorPtr = nullptr;
        void* depthPtr = nullptr;
        TexMeta color{};
        TexMeta depth{};
        DXGI_FORMAT rtvFormat = DXGI_FORMAT_UNKNOWN;
        DXGI_FORMAT dsvFormat = DXGI_FORMAT_UNKNOWN;
        uint64_t binds = 0;
        uint64_t prevBinds = 0;
        double firstSeen = 0.0;
        double lastSeen = 0.0;
        bool logged = false;
    };

    std::mutex g_mutex;
    std::mutex g_logMutex;
    std::unordered_map<ID3D11DeviceContext*, CtxState> g_contexts;
    std::unordered_map<ID3D11Texture2D*, DepthInfo> g_depthInfo;
    std::unordered_map<uint64_t, PairInfo> g_pairs;
    std::unordered_set<uint64_t> g_loggedCopyKeys;
    std::chrono::steady_clock::time_point g_startTime;
    CaptureDemand demand;
    std::atomic<bool> g_running{ true };
    std::atomic<bool> g_active{ false };
    std::atomic<uint32_t> g_seqCount{ 0 };
    std::atomic<bool> g_traceGo{ false };
    std::atomic<int64_t> g_traceStartMs{ 0 };
    std::atomic<uint32_t> g_traceCount{ 0 };
    std::mutex g_dumpMutex;
    std::unordered_set<uint64_t> g_dumpedTextures;
    HANDLE g_instanceMutex = nullptr;
    HANDLE g_mmfHandle = nullptr;
    SharedGameHeader* g_mmfView = nullptr;

    // ---- capture engine ----
    // The probe identified the AC layout: two final per-eye R8G8B8A8 color
    // textures are copied into MISC_SHARED textures (the OpenVR submission
    // path), and a single double-wide R32_TYPELESS scene depth holds both eyes
    // (left half / right half). We copy those into our own shared textures and
    // publish the handles through the MMF. The logic is property-based so it
    // also works for other D3D11 titles that copy per-eye color to shared
    // textures and render a wide (2x) or per-eye float depth buffer.
    std::mutex g_capMutex;
    struct DepthCandidate
    {
        ID3D11Texture2D* tex = nullptr; // AddRef'd
        TexMeta meta{};
        double time = 0.0;
    };
    static constexpr int kMaxDepthCandidates = 8;

    struct CaptureState
    {
        ID3D11Device* device = nullptr;      // AddRef'd
        ID3D11Texture2D* color[2]{};
        uint64_t colorHandle[2]{};
        // Shared capture depth. When the game renders both eyes into one
        // double-wide depth buffer we share that whole texture (partial copies
        // of depth-stencil resources are unsupported), else one per eye.
        ID3D11Texture2D* depthWide = nullptr; // AddRef'd
        uint64_t depthWideHandle = 0;
        uint32_t depthWideW = 0, depthWideH = 0;
        ID3D11Texture2D* depth[2]{};
        uint64_t depthHandle[2]{};
        uint32_t eyeW = 0, eyeH = 0;
        DXGI_FORMAT colorFmt = DXGI_FORMAT_UNKNOWN;
        DXGI_FORMAT depthResFmt = DXGI_FORMAT_UNKNOWN;
        DXGI_FORMAT depthSrvFmt = DXGI_FORMAT_UNKNOWN;
        bool depthDoubleWide = false;
        uint64_t frameIndex = 0;
        uint32_t eyeCount = 0;
        uint32_t eyeState = 0;
        uintptr_t lastColorSrc = 0;
        double lastCapture = 0.0;
        // Recently bound depth textures (scene depth is the one whose
        // dimensions match the eye, or 2*eye for double-wide stereo).
        DepthCandidate depthCands[kMaxDepthCandidates];
    };
    CaptureState g_cap;

    thread_local bool tl_internal = false;

    // ---- projection / depth-range recovery ----
    // Games upload their eye projection matrix in a constant buffer every
    // frame. We scan small constant-buffer uploads (Map/Unmap and
    // UpdateSubresource) for a 4x4 perspective matrix and derive near/far
    // (and reversed-Z) from it, so the warp uses the game's real depth range
    // without per-title configuration. The app can still override the range.
    std::atomic<uint32_t> g_haveCapture{ 0 };
    std::atomic<float> g_projNear{ 0.0f };
    std::atomic<float> g_projFar{ 0.0f };
    std::atomic<int> g_projRev{ -1 };
    std::atomic<int64_t> g_projNextScanMs{ 0 };
    std::mutex g_projMutex;
    struct ProjCandidate
    {
        float nearZ = 0.0f, farZ = 0.0f;
        bool reversed = false;
        double hits = 0.0;
        double last = 0.0;
    };
    ProjCandidate g_projCands[8];
    int g_projCandCount = 0;
    float g_projPublishedNear = 0.0f, g_projPublishedFar = 0.0f;
    bool g_projPublishedRev = false;
    double g_projLastLog = -10.0;

    // Detour function types
    using FnOMSetRenderTargets = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView* const*, ID3D11DepthStencilView*);
    using FnOMSetRenderTargetsAndUAVs = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView* const*, ID3D11DepthStencilView*, UINT, UINT, ID3D11UnorderedAccessView* const*, const UINT*);
    using FnClearDepthStencilView = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11DepthStencilView*, UINT, FLOAT, UINT8);
    using FnClearRenderTargetView = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11RenderTargetView*, const FLOAT[4]);
    using FnClearState = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*);
    using FnCopyResource = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, ID3D11Resource*);
    using FnCopySubresourceRegion = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*);
    using FnResolveSubresource = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, ID3D11Resource*, UINT, DXGI_FORMAT);
    using FnClearView = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext1*, ID3D11View*, const FLOAT[4], UINT, const D3D11_RECT*);
    using FnMap = HRESULT(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE*);
    using FnUnmap = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT);
    using FnUpdateSubresource = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, const D3D11_BOX*, const void*, UINT, UINT);

    void LogMsg(const char* fmt, ...)
    {
        wchar_t tempPath[MAX_PATH]{};
        if (!GetTempPathW(MAX_PATH, tempPath))
            return;
        wchar_t logFile[MAX_PATH]{};
        swprintf_s(logFile, L"%sGameCaptureHook.log", tempPath);

        std::lock_guard<std::mutex> lock(g_logMutex);
        FILE* f = nullptr;
        if (_wfopen_s(&f, logFile, L"a") == 0 && f)
        {
            const double t = g_startTime.time_since_epoch().count() == 0 ? 0.0 :
                std::chrono::duration<double>(Clock::now() - g_startTime).count();
            fprintf(f, "[%8.3f] ", t);
            va_list args;
            va_start(args, fmt);
            vfprintf(f, fmt, args);
            va_end(args);
            fprintf(f, "\n");
            fclose(f);
        }
    }

    double ElapsedNow()
    {
        if (g_startTime.time_since_epoch().count() == 0)
            return 0.0;
        return std::chrono::duration<double>(Clock::now() - g_startTime).count();
    }

    // Each D3D11 method can have different implementations for immediate and
    // deferred contexts (and single-threaded variants). MinHook must therefore
    // keep one trampoline per distinct target address; at call time we resolve
    // the right original from the caller context's vtable slot.
    template <typename Fn>
    struct HookTable
    {
        static constexpr int kMaxTargets = 8;
        void* targets[kMaxTargets]{};
        void* originals[kMaxTargets]{};
        int count = 0;

        void Install(const char* name, void* target, void* detour)
        {
            if (!target)
                return;
            for (int i = 0; i < count; ++i)
                if (targets[i] == target)
                    return;
            if (count >= kMaxTargets)
            {
                LogMsg("HookTable(%s) full", name);
                return;
            }
            void* orig = nullptr;
            const MH_STATUS st = MH_CreateHook(target, detour, &orig);
            if (st != MH_OK)
            {
                LogMsg("MH_CreateHook(%s @ %p) failed: %d (%s)", name, target, (int)st, MH_StatusToString(st));
                return;
            }
            targets[count] = target;
            originals[count] = orig;
            ++count;
            LogMsg("MH_CreateHook(%s @ %p) OK", name, target);
        }

        Fn Resolve(ID3D11DeviceContext* ctx, int vtableIndex) const
        {
            if (count == 0 || !ctx)
                return nullptr;
            void* fn = (*reinterpret_cast<void***>(ctx))[vtableIndex];
            for (int i = 0; i < count; ++i)
                if (targets[i] == fn)
                    return reinterpret_cast<Fn>(originals[i]);
            return reinterpret_cast<Fn>(originals[0]);
        }
    };

    HookTable<FnOMSetRenderTargets> g_omSetRenderTargets;
    HookTable<FnOMSetRenderTargetsAndUAVs> g_omSetRenderTargetsAndUAVs;
    HookTable<FnClearDepthStencilView> g_clearDepthStencilView;
    HookTable<FnClearRenderTargetView> g_clearRenderTargetView;
    HookTable<FnClearState> g_clearState;
    HookTable<FnCopyResource> g_copyResource;
    HookTable<FnCopySubresourceRegion> g_copySubresourceRegion;
    HookTable<FnResolveSubresource> g_resolveSubresource;
    HookTable<FnClearView> g_clearView;
    HookTable<FnMap> g_map;
    HookTable<FnUnmap> g_unmap;
    HookTable<FnUpdateSubresource> g_updateSubresource;

    uint64_t Mix64(uint64_t x)
    {
        x += 0x9E3779B97F4A7C15ULL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9ULL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBULL;
        return x ^ (x >> 31);
    }

    uint64_t PairKey(const void* a, const void* b)
    {
        return Mix64(reinterpret_cast<uint64_t>(a)) ^ (Mix64(reinterpret_cast<uint64_t>(b)) * 0x9E3779B97F4A7C15ULL);
    }

    uint64_t CopyKey(const void* a, const void* b, uint64_t extra)
    {
        return Mix64(reinterpret_cast<uint64_t>(a) ^ (reinterpret_cast<uint64_t>(b) << 1)) ^ Mix64(extra);
    }

    bool TraceAllowed()
    {
        if (!g_traceGo.load(std::memory_order_relaxed))
            return false;
        const double now = ElapsedNow();
        const double start = static_cast<double>(g_traceStartMs.load(std::memory_order_relaxed)) / 1000.0;
        return now >= start && now < start + kTraceDuration;
    }

    bool TraceReserve()
    {
        if (!TraceAllowed())
            return false;
        const uint32_t n = g_traceCount.fetch_add(1, std::memory_order_relaxed);
        return n < kTraceCap;
    }

    // Parse a 4x4 perspective projection matrix at m[0..15] (either storage
    // convention) and derive near/far/reversed-Z. Returns true if it matches a
    // perspective projection with a plausible positive depth range.
    bool ParseProjection(const float* m, float& nearOut, float& farOut, bool& revOut)
    {
        const float eps = 2e-4f;
        for (int layout = 0; layout < 2; ++layout)
        {
            auto M = [&](int r, int c) -> float { return layout == 0 ? m[r * 4 + c] : m[c * 4 + r]; };
            if (std::fabs(M(0, 1)) > eps || std::fabs(M(0, 2)) > eps || std::fabs(M(0, 3)) > eps) continue;
            if (std::fabs(M(1, 0)) > eps || std::fabs(M(1, 2)) > eps || std::fabs(M(1, 3)) > eps) continue;
            if (std::fabs(M(3, 0)) > eps || std::fabs(M(3, 1)) > eps || std::fabs(M(3, 3)) > eps) continue;
            const float sx = M(0, 0), sy = M(1, 1);
            if (!(sx > 0.05f && sx < 100.0f && sy > 0.05f && sy < 100.0f)) continue;
            const float wz = M(2, 3);
            if (std::fabs(std::fabs(wz) - 1.0f) > 0.02f) continue;
            const float A = M(2, 2) / wz;
            const float B = M(3, 2) / wz;
            if (!std::isfinite(A) || !std::isfinite(B) || std::fabs(B) < 1e-7f) continue;
            float nearZ = 0.0f, farZ = 0.0f;
            bool rev = false;
            if (A > 1.0f + 1e-6f && B > 0.0f) // standard Z
            {
                nearZ = B / A;
                farZ = B / (A - 1.0f);
            }
            else if (A > 1.0f - 1e-6f && A <= 1.0f + 1e-6f && B > 0.0f) // infinite far plane
            {
                nearZ = B;
                farZ = 100000.0f;
            }
            else if (A < -1e-6f && B < 0.0f) // reversed Z
            {
                rev = true;
                farZ = B / A;
                nearZ = B / (A - 1.0f);
            }
            else if (std::fabs(A) <= 1e-6f && B < 0.0f) // reversed, infinite far
            {
                rev = true;
                nearZ = -B;
                farZ = 100000.0f;
            }
            else continue;
            if (!(nearZ > 1e-4f && nearZ < 50.0f && farZ > nearZ * 1.001f && farZ <= 1e7f)) continue;
            nearOut = nearZ; farOut = farZ; revOut = rev;
            return true;
        }
        return false;
    }

    void RecordProjection(float nearZ, float farZ, bool rev, bool asymmetric, double now)
    {
        std::lock_guard<std::mutex> lock(g_projMutex);
        const double weight = asymmetric ? 4.0 : 1.0;
        int found = -1;
        for (int i = 0; i < g_projCandCount; ++i)
        {
            ProjCandidate& c = g_projCands[i];
            if (c.reversed == rev &&
                std::fabs(c.nearZ - nearZ) <= 1e-3f * std::max(1.0f, std::fabs(c.nearZ)) &&
                std::fabs(c.farZ - farZ) <= 1e-3f * std::max(1.0f, std::fabs(c.farZ)))
            {
                found = i;
                break;
            }
        }
        if (found >= 0)
        {
            g_projCands[found].hits += weight;
            g_projCands[found].last = now;
        }
        else
        {
            int slot = -1;
            if (g_projCandCount < 8) slot = g_projCandCount++;
            else
            {
                slot = 0;
                for (int i = 1; i < 8; ++i)
                    if (g_projCands[i].last < g_projCands[slot].last) slot = i;
            }
            g_projCands[slot] = ProjCandidate{ nearZ, farZ, rev, weight, now };
        }
        int best = -1;
        double bestScore = -1.0;
        double bestLast = -1.0;
        for (int i = 0; i < g_projCandCount; ++i)
        {
            if (now - g_projCands[i].last > 3.0) continue;
            if (g_projCands[i].hits > bestScore ||
                (g_projCands[i].hits == bestScore && g_projCands[i].last > bestLast))
            {
                bestScore = g_projCands[i].hits;
                bestLast = g_projCands[i].last;
                best = i;
            }
        }
        if (best < 0) return;
        const ProjCandidate& b = g_projCands[best];
        g_projNear.store(b.nearZ, std::memory_order_relaxed);
        g_projFar.store(b.farZ, std::memory_order_relaxed);
        g_projRev.store(b.reversed ? 1 : 0, std::memory_order_relaxed);
        const bool changed = std::fabs(b.nearZ - g_projPublishedNear) > 1e-4f * std::max(1.0f, g_projPublishedNear) ||
            std::fabs(b.farZ - g_projPublishedFar) > 1e-4f * std::max(1.0f, g_projPublishedFar) ||
            b.reversed != g_projPublishedRev;
        if (changed || now - g_projLastLog > 5.0)
        {
            g_projPublishedNear = b.nearZ;
            g_projPublishedFar = b.farZ;
            g_projPublishedRev = b.reversed;
            g_projLastLog = now;
            LogMsg("PROJECTION near=%.4f far=%.2f reversedZ=%d hits=%.0f", b.nearZ, b.farZ, b.reversed ? 1 : 0, b.hits);
        }
    }

    void ScanProjection(const void* data, UINT bytes)
    {
        if (!data || bytes < 64 || !g_haveCapture.load(std::memory_order_relaxed))
            return;
        const double now = ElapsedNow();
        const int64_t nowMs = static_cast<int64_t>(now * 1000.0);
        if (nowMs < g_projNextScanMs.load(std::memory_order_relaxed))
            return;
        const UINT sizeFloats = std::min<UINT>(bytes, 4096u) / 4u;
        const float* f = static_cast<const float*>(data);
        for (UINT off = 0; off + 16 <= sizeFloats; off += 4)
        {
            float nearZ = 0.0f, farZ = 0.0f;
            bool rev = false;
            if (!ParseProjection(f + off, nearZ, farZ, rev)) continue;
            // Off-centre projection terms indicate a stereo/VR eye projection;
            // prefer those over shadow-map or UI projections.
            auto M = [&](int r, int c) -> float { return f[off + r * 4 + c]; };
            auto T = [&](int r, int c) -> float { return f[off + c * 4 + r]; };
            const bool asymRow = std::fabs(M(2, 0)) > 1e-4f || std::fabs(M(2, 1)) > 1e-4f;
            const bool asymCol = std::fabs(T(2, 0)) > 1e-4f || std::fabs(T(2, 1)) > 1e-4f;
            RecordProjection(nearZ, farZ, rev, asymRow || asymCol, now);
            // Throttle scanning once a projection is known, while still
            // re-checking periodically in case the scene range changes.
            g_projNextScanMs.store(nowMs + 250, std::memory_order_relaxed);
            return;
        }
    }

    void VpStr(ID3D11DeviceContext* ctx, char* out, size_t n)
    {
        D3D11_VIEWPORT vps[2]{};
        UINT num = 2;
        const bool prevInternal = tl_internal;
        tl_internal = true;
        if (ctx)
            ctx->RSGetViewports(&num, vps);
        tl_internal = prevInternal;
        if (num == 1)
            _snprintf_s(out, n, _TRUNCATE, "vp=%ux%u@%d,%d", (UINT)vps[0].Width, (UINT)vps[0].Height, (int)vps[0].TopLeftX, (int)vps[0].TopLeftY);
        else if (num >= 2)
            _snprintf_s(out, n, _TRUNCATE, "vpN=%u [%ux%u@%d,%d | %ux%u@%d,%d]", num,
                (UINT)vps[0].Width, (UINT)vps[0].Height, (int)vps[0].TopLeftX, (int)vps[0].TopLeftY,
                (UINT)vps[1].Width, (UINT)vps[1].Height, (int)vps[1].TopLeftX, (int)vps[1].TopLeftY);
        else
            _snprintf_s(out, n, _TRUNCATE, "vpN=0");
    }

    bool IsDumpableFormat(DXGI_FORMAT f)
    {
        switch (f)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_R16G16B16A16_TYPELESS:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
        case DXGI_FORMAT_R16G16B16A16_UNORM:
        case DXGI_FORMAT_R11G11B10_FLOAT:
        case DXGI_FORMAT_R32_TYPELESS:
        case DXGI_FORMAT_D32_FLOAT:
        case DXGI_FORMAT_R32_FLOAT:
        case DXGI_FORMAT_R24G8_TYPELESS:
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
        case DXGI_FORMAT_R24_UNORM_X8_TYPELESS:
            return true;
        default:
            return false;
        }
    }

    void DumpTex(ID3D11DeviceContext* ctx, ID3D11Texture2D* tex, const TexMeta& m, const char* tag)
    {
        if (!ctx || !tex || !g_running.load() || !TraceAllowed())
            return;
        if (m.width < kTraceMinDim || m.height < kTraceMinDim)
            return;
        if (static_cast<uint64_t>(m.width) * m.height > 4032ull * 2240ull)
            return;
        if (!IsDumpableFormat(m.format))
            return;
        if (ctx->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE)
            return;
        {
            std::lock_guard<std::mutex> lock(g_dumpMutex);
            if (g_dumpedTextures.count(reinterpret_cast<uint64_t>(tex)))
                return;
            if (g_dumpedTextures.size() >= 40)
                return;
        }

        ID3D11Device* dev = nullptr;
        const bool prevInternal = tl_internal;
        tl_internal = true;
        ctx->GetDevice(&dev);
        if (!dev)
        {
            tl_internal = prevInternal;
            return;
        }

        D3D11_TEXTURE2D_DESC d{};
        tex->GetDesc(&d);
        DXGI_FORMAT tryFmts[4]{};
        int nt = 0;
        tryFmts[nt++] = d.Format;
        if (d.Format == DXGI_FORMAT_R32_TYPELESS)
            tryFmts[nt++] = DXGI_FORMAT_R32_FLOAT;
        if (d.Format == DXGI_FORMAT_R24G8_TYPELESS)
        {
            tryFmts[nt++] = DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
            tryFmts[nt++] = DXGI_FORMAT_R24G8_TYPELESS;
        }

        wchar_t tempPath[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempPath);
        wchar_t dir[MAX_PATH]{};
        swprintf_s(dir, L"%svmt_dumps", tempPath);
        CreateDirectoryW(dir, nullptr);

        for (int i = 0; i < nt; ++i)
        {
            D3D11_TEXTURE2D_DESC sd = d;
            sd.MipLevels = 1;
            sd.ArraySize = 1;
            sd.SampleDesc.Count = 1;
            sd.SampleDesc.Quality = 0;
            sd.Format = tryFmts[i];
            sd.Usage = D3D11_USAGE_STAGING;
            sd.BindFlags = 0;
            sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            sd.MiscFlags = 0;
            ID3D11Texture2D* st = nullptr;
            HRESULT hr = dev->CreateTexture2D(&sd, nullptr, &st);
            if (FAILED(hr) || !st)
                continue;
            ctx->CopyResource(st, tex);
            D3D11_MAPPED_SUBRESOURCE map{};
            hr = ctx->Map(st, 0, D3D11_MAP_READ, 0, &map);
            if (FAILED(hr) || !map.pData)
            {
                st->Release();
                continue;
            }
            uint32_t hdr[8]{};
            memcpy(hdr, "VRAW", 4);
            hdr[1] = m.width;
            hdr[2] = m.height;
            hdr[3] = static_cast<uint32_t>(d.Format);
            hdr[4] = static_cast<uint32_t>(tryFmts[i]);
            hdr[5] = map.RowPitch;
            hdr[6] = d.MipLevels;
            hdr[7] = d.ArraySize;
            wchar_t path[MAX_PATH]{};
            swprintf_s(path, L"%s\\%p_%hs_%ux%u_f%u.raw", dir, tex, tag, m.width, m.height, static_cast<unsigned>(d.Format));
            FILE* f = nullptr;
            if (_wfopen_s(&f, path, L"wb") == 0 && f)
            {
                fwrite(hdr, sizeof(hdr), 1, f);
                UINT bpp = 4;
                switch (d.Format)
                {
                case DXGI_FORMAT_R16G16B16A16_TYPELESS:
                case DXGI_FORMAT_R16G16B16A16_FLOAT:
                case DXGI_FORMAT_R16G16B16A16_UNORM:
                case DXGI_FORMAT_R16G16B16A16_UINT:
                case DXGI_FORMAT_R16G16B16A16_SNORM:
                case DXGI_FORMAT_R16G16B16A16_SINT:
                case DXGI_FORMAT_R32G32_TYPELESS:
                case DXGI_FORMAT_R32G32_FLOAT:
                case DXGI_FORMAT_R32G32_UINT:
                case DXGI_FORMAT_R32G32_SINT:
                case DXGI_FORMAT_R32G8X24_TYPELESS:
                case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
                    bpp = 8;
                    break;
                case DXGI_FORMAT_R32G32B32A32_TYPELESS:
                case DXGI_FORMAT_R32G32B32A32_FLOAT:
                case DXGI_FORMAT_R32G32B32A32_UINT:
                case DXGI_FORMAT_R32G32B32A32_SINT:
                    bpp = 16;
                    break;
                default:
                    bpp = 4;
                    break;
                }
                const UINT rowBytes = m.width * bpp;
                for (UINT y = 0; y < m.height; ++y)
                    fwrite(static_cast<const uint8_t*>(map.pData) + static_cast<size_t>(y) * map.RowPitch, 1, rowBytes, f);
                fclose(f);
                {
                    std::lock_guard<std::mutex> lock(g_dumpMutex);
                    g_dumpedTextures.insert(reinterpret_cast<uint64_t>(tex));
                }
                LogMsg("DUMP %s tex=%p %ux%u srcFmt=%u stageFmt=%u mips=%u arr=%u pitch=%u -> %ls",
                    tag, tex, m.width, m.height, static_cast<unsigned>(d.Format), static_cast<unsigned>(tryFmts[i]),
                    d.MipLevels, d.ArraySize, map.RowPitch, path);
            }
            ctx->Unmap(st, 0);
            st->Release();
            tl_internal = prevInternal;
            dev->Release();
            return;
        }
        tl_internal = prevInternal;
        dev->Release();
    }

    TexMeta MetaFromTexture(ID3D11Texture2D* tex)
    {
        TexMeta m{};
        if (!tex)
            return m;
        D3D11_TEXTURE2D_DESC d{};
        tex->GetDesc(&d);
        m.width = d.Width;
        m.height = d.Height;
        m.format = d.Format;
        m.miscFlags = d.MiscFlags;
        m.bindFlags = d.BindFlags;
        m.usage = d.Usage;
        m.mipLevels = d.MipLevels;
        m.arraySize = d.ArraySize;
        m.samples = d.SampleDesc.Count;
        if (d.MiscFlags & (D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX | D3D11_RESOURCE_MISC_SHARED_NTHANDLE))
        {
            IDXGIResource* xr = nullptr;
            if (SUCCEEDED(tex->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(&xr))) && xr)
            {
                HANDLE h = nullptr;
                if (SUCCEEDED(xr->GetSharedHandle(&h)))
                    m.sharedHandle = reinterpret_cast<uint64_t>(h);
                xr->Release();
            }
        }
        return m;
    }

    DXGI_FORMAT RtvFormat(ID3D11RenderTargetView* v)
    {
        if (!v)
            return DXGI_FORMAT_UNKNOWN;
        D3D11_RENDER_TARGET_VIEW_DESC d{};
        v->GetDesc(&d);
        return d.Format;
    }

    DXGI_FORMAT DsvFormat(ID3D11DepthStencilView* v)
    {
        if (!v)
            return DXGI_FORMAT_UNKNOWN;
        D3D11_DEPTH_STENCIL_VIEW_DESC d{};
        v->GetDesc(&d);
        return d.Format;
    }

    ID3D11Texture2D* ViewTexture(ID3D11View* view, TexMeta* metaOut = nullptr)
    {
        if (!view)
            return nullptr;
        ID3D11Resource* res = nullptr;
        view->GetResource(&res);
        if (!res)
            return nullptr;
        ID3D11Texture2D* tex = nullptr;
        const HRESULT hr = res->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex));
        res->Release();
        if (FAILED(hr) || !tex)
            return nullptr;
        if (metaOut)
            *metaOut = MetaFromTexture(tex);
        return tex;
    }

    // ---- capture engine helpers ----

    DXGI_FORMAT DepthSrvFormat(DXGI_FORMAT f)
    {
        switch (f)
        {
        case DXGI_FORMAT_R32_TYPELESS:
        case DXGI_FORMAT_D32_FLOAT:
        case DXGI_FORMAT_R32_FLOAT:
            return DXGI_FORMAT_R32_FLOAT;
        case DXGI_FORMAT_R24G8_TYPELESS:
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
        case DXGI_FORMAT_R24_UNORM_X8_TYPELESS:
            return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
        default:
            return f;
        }
    }

    bool IsDepthFormat(DXGI_FORMAT f)
    {
        switch (f)
        {
        case DXGI_FORMAT_R32_TYPELESS:
        case DXGI_FORMAT_D32_FLOAT:
        case DXGI_FORMAT_R32_FLOAT:
        case DXGI_FORMAT_R24G8_TYPELESS:
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
        case DXGI_FORMAT_R24_UNORM_X8_TYPELESS:
            return true;
        default:
            return false;
        }
    }

    uint64_t SharedHandleOf(ID3D11Texture2D* tex)
    {
        if (!tex)
            return 0;
        IDXGIResource* xr = nullptr;
        if (SUCCEEDED(tex->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(&xr))) && xr)
        {
            HANDLE h = nullptr;
            const bool ok = SUCCEEDED(xr->GetSharedHandle(&h));
            xr->Release();
            if (ok)
                return reinterpret_cast<uint64_t>(h);
        }
        return 0;
    }

    void ReleaseCaptureTexturesLocked()
    {
        for (int i = 0; i < 2; ++i)
        {
            if (g_cap.color[i]) { g_cap.color[i]->Release(); g_cap.color[i] = nullptr; }
            if (g_cap.depth[i]) { g_cap.depth[i]->Release(); g_cap.depth[i] = nullptr; }
            g_cap.colorHandle[i] = 0;
            g_cap.depthHandle[i] = 0;
        }
        if (g_cap.depthWide) { g_cap.depthWide->Release(); g_cap.depthWide = nullptr; }
        g_cap.depthWideHandle = 0;
        g_cap.depthWideW = g_cap.depthWideH = 0;
        g_cap.eyeW = g_cap.eyeH = 0;
        g_cap.colorFmt = DXGI_FORMAT_UNKNOWN;
        g_cap.depthResFmt = DXGI_FORMAT_UNKNOWN;
        g_cap.depthSrvFmt = DXGI_FORMAT_UNKNOWN;
        g_cap.depthDoubleWide = false;
        g_cap.eyeCount = 0;
        g_cap.eyeState = 0;
        g_cap.lastColorSrc = 0;
    }

    bool CreateSharedTexture(ID3D11Device* dev, uint32_t w, uint32_t h, DXGI_FORMAT fmt,
        UINT bindFlags, ID3D11Texture2D** out, uint64_t* handleOut)
    {
        D3D11_TEXTURE2D_DESC d{};
        d.Width = w;
        d.Height = h;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Format = fmt;
        d.SampleDesc.Count = 1;
        d.Usage = D3D11_USAGE_DEFAULT;
        d.BindFlags = bindFlags;
        d.MiscFlags = D3D11_RESOURCE_MISC_SHARED;
        const HRESULT hr = dev->CreateTexture2D(&d, nullptr, out);
        if (FAILED(hr) || !*out)
        {
            LogMsg("CreateTexture2D(shared %ux%u fmt=%u bind=0x%X) failed 0x%08X", w, h, (uint32_t)fmt, bindFlags, (uint32_t)hr);
            return false;
        }
        *handleOut = SharedHandleOf(*out);
        if (!*handleOut)
        {
            LogMsg("GetSharedHandle failed for %ux%u fmt=%u", w, h, (uint32_t)fmt);
            return false;
        }
        return true;
    }

    struct DepthChoice
    {
        ID3D11Texture2D* tex = nullptr; // AddRef'd, owned by caller
        TexMeta meta{};
        bool doubleWide = false;
    };

    // Pick the most recently bound depth texture that matches the eye size:
    // prefer a double-wide (2*eyeW) float depth, fall back to per-eye depth.
    DepthChoice ChooseSceneDepthLocked(uint32_t eyeW, uint32_t eyeH)
    {
        DepthChoice out;
        const DepthCandidate* bestWide = nullptr;
        const DepthCandidate* bestEye = nullptr;
        for (int i = 0; i < kMaxDepthCandidates; ++i)
        {
            const DepthCandidate& c = g_cap.depthCands[i];
            if (!c.tex)
                continue;
            if (c.meta.width == eyeW * 2 && c.meta.height == eyeH)
            {
                if (!bestWide || c.time > bestWide->time)
                    bestWide = &c;
            }
            else if (c.meta.width == eyeW && c.meta.height == eyeH)
            {
                if (!bestEye || c.time > bestEye->time)
                    bestEye = &c;
            }
        }
        if (bestWide)
        {
            out.tex = bestWide->tex;
            out.meta = bestWide->meta;
            out.doubleWide = true;
            out.tex->AddRef();
        }
        else if (bestEye)
        {
            out.tex = bestEye->tex;
            out.meta = bestEye->meta;
            out.doubleWide = false;
            out.tex->AddRef();
        }
        return out;
    }

    bool EnsureCaptureTexturesLocked(ID3D11Device* dev, uint32_t w, uint32_t h, DXGI_FORMAT colorFmt,
        const DepthChoice& depth)
    {
        DXGI_FORMAT depthResFmt = depth.meta.format;
        if (depthResFmt == DXGI_FORMAT_D32_FLOAT)
            depthResFmt = DXGI_FORMAT_R32_TYPELESS;
        else if (depthResFmt == DXGI_FORMAT_D24_UNORM_S8_UINT)
            depthResFmt = DXGI_FORMAT_R24G8_TYPELESS;
        const uint32_t depthW = depth.doubleWide ? w * 2 : w;
        const uint32_t depthH = h;
        const bool hasDepth = depth.tex != nullptr;

        if (g_cap.device == dev && g_cap.eyeW == w && g_cap.eyeH == h &&
            g_cap.colorFmt == colorFmt && g_cap.depthResFmt == depthResFmt &&
            g_cap.depthDoubleWide == depth.doubleWide &&
            g_cap.depthWideW == (depth.doubleWide ? depthW : 0) &&
            g_cap.depthWideH == (depth.doubleWide ? depthH : 0) &&
            g_cap.color[0] && g_cap.color[1] &&
            (depth.doubleWide ? g_cap.depthWide != nullptr
                              : (!hasDepth || g_cap.depth[0] != nullptr)))
            return true;

        ReleaseCaptureTexturesLocked();
        if (g_cap.device) { g_cap.device->Release(); g_cap.device = nullptr; }
        dev->AddRef();
        g_cap.device = dev;

        for (int i = 0; i < 2; ++i)
        {
            if (!CreateSharedTexture(dev, w, h, colorFmt, D3D11_BIND_SHADER_RESOURCE,
                    &g_cap.color[i], &g_cap.colorHandle[i]))
            {
                ReleaseCaptureTexturesLocked();
                return false;
            }
        }
        if (depth.doubleWide)
        {
            if (!CreateSharedTexture(dev, depthW, depthH, depthResFmt,
                    D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_DEPTH_STENCIL,
                    &g_cap.depthWide, &g_cap.depthWideHandle))
            {
                ReleaseCaptureTexturesLocked();
                return false;
            }
            g_cap.depthWideW = depthW;
            g_cap.depthWideH = depthH;
        }
        else if (hasDepth)
        {
            for (int i = 0; i < 2; ++i)
            {
                if (!CreateSharedTexture(dev, w, h, depthResFmt,
                        D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_DEPTH_STENCIL,
                        &g_cap.depth[i], &g_cap.depthHandle[i]))
                {
                    ReleaseCaptureTexturesLocked();
                    return false;
                }
            }
        }
        g_cap.eyeW = w;
        g_cap.eyeH = h;
        g_cap.colorFmt = colorFmt;
        g_cap.depthResFmt = depthResFmt;
        g_cap.depthSrvFmt = hasDepth ? DepthSrvFormat(depthResFmt) : DXGI_FORMAT_UNKNOWN;
        g_cap.depthDoubleWide = depth.doubleWide;
        g_cap.eyeCount = 0;
        g_cap.eyeState = 0;
        g_cap.frameIndex = 0;
        LogMsg("CAPTURE textures %ux%u colorFmt=%u depth=%s %ux%u resFmt=%u srvFmt=%u colorH=%llX depthH=%llX",
            w, h, (uint32_t)colorFmt, depth.doubleWide ? "doublewide" : "per-eye",
            depth.doubleWide ? depthW : w, depthH, (uint32_t)depthResFmt, (uint32_t)g_cap.depthSrvFmt,
            (unsigned long long)g_cap.colorHandle[0],
            (unsigned long long)(depth.doubleWide ? g_cap.depthWideHandle : g_cap.depthHandle[0]));
        return true;
    }

    void PublishCaptureLocked()
    {
        if (!g_mmfView)
            return;
        SharedGameHeader* h = g_mmfView;
        h->sequence++;
        std::atomic_thread_fence(std::memory_order_release);
        h->frameIndex = g_cap.frameIndex;
        h->width = g_cap.eyeW;
        h->height = g_cap.eyeH;
        h->colorFormat = (uint32_t)g_cap.colorFmt;
        h->depthFormat = (uint32_t)g_cap.depthSrvFmt;
        float nearZ = g_projNear.load(std::memory_order_relaxed);
        float farZ = g_projFar.load(std::memory_order_relaxed);
        int rev = g_projRev.load(std::memory_order_relaxed);
        if (!(nearZ > 0.0f && farZ > nearZ && farZ <= 1e7f))
        {
            nearZ = 0.1f;
            farZ = 1000.0f;
            rev = 0;
        }
        h->depthReversedZ = rev > 0 ? 1u : 0u;
        h->nearZ = nearZ;
        h->farZ = farZ;
        h->slotCount = 1;
        h->leftColor[0] = g_cap.colorHandle[0];
        h->rightColor[0] = g_cap.colorHandle[1];
        if (g_cap.depthDoubleWide)
        {
            h->leftDepth[0] = g_cap.depthWideHandle;
            h->rightDepth[0] = g_cap.depthWideHandle;
            h->depthDoubleWide = 1;
        }
        else
        {
            h->leftDepth[0] = g_cap.depthHandle[0];
            h->rightDepth[0] = g_cap.depthHandle[1];
            h->depthDoubleWide = 0;
        }
        h->eyeState = g_cap.eyeState;
        std::atomic_thread_fence(std::memory_order_release);
        h->sequence++;
    }

    void TrackSceneDepth(ID3D11Texture2D* tex, const TexMeta& meta, double now)
    {
        if (!tex || meta.width < 512 || meta.height < 512)
            return;
        if (!IsDepthFormat(meta.format))
            return;
        std::lock_guard<std::mutex> lock(g_capMutex);
        int slot = -1;
        for (int i = 0; i < kMaxDepthCandidates; ++i)
        {
            if (g_cap.depthCands[i].tex == tex)
            {
                g_cap.depthCands[i].meta = meta;
                g_cap.depthCands[i].time = now;
                return;
            }
            if (slot < 0 && !g_cap.depthCands[i].tex)
                slot = i;
        }
        if (slot < 0)
        {
            // evict the oldest candidate
            slot = 0;
            for (int i = 1; i < kMaxDepthCandidates; ++i)
                if (g_cap.depthCands[i].time < g_cap.depthCands[slot].time)
                    slot = i;
            if (g_cap.depthCands[slot].tex)
                g_cap.depthCands[slot].tex->Release();
        }
        tex->AddRef();
        g_cap.depthCands[slot].tex = tex;
        g_cap.depthCands[slot].meta = meta;
        g_cap.depthCands[slot].time = now;
        LogMsg("DEPTH CANDIDATE %p %ux%u fmt=%u", tex, meta.width, meta.height, (uint32_t)meta.format);
    }

    void CaptureEyeColor(ID3D11DeviceContext* ctx, ID3D11Texture2D* src, const TexMeta& sm)
    {
        if (!ctx || !src || sm.width < 256 || sm.height < 256)
            return;

        ID3D11Device* dev = nullptr;
        const bool prevInternal = tl_internal;
        tl_internal = true;
        ctx->GetDevice(&dev);
        tl_internal = prevInternal;
        if (!dev)
            return;

        DXGI_FORMAT colorFmt = sm.format;
        if (colorFmt == DXGI_FORMAT_R8G8B8A8_TYPELESS)
            colorFmt = DXGI_FORMAT_R8G8B8A8_UNORM;
        else if (colorFmt == DXGI_FORMAT_R16G16B16A16_TYPELESS)
            colorFmt = DXGI_FORMAT_R16G16B16A16_FLOAT;
        else if (colorFmt == DXGI_FORMAT_R10G10B10A2_TYPELESS)
            colorFmt = DXGI_FORMAT_R10G10B10A2_UNORM;

        std::lock_guard<std::mutex> lock(g_capMutex);
        DepthChoice depth = ChooseSceneDepthLocked(sm.width, sm.height);
        if (!EnsureCaptureTexturesLocked(dev, sm.width, sm.height, colorFmt, depth))
        {
            if (depth.tex) depth.tex->Release();
            dev->Release();
            return;
        }
        g_haveCapture.store(1, std::memory_order_relaxed);

        if (g_cap.eyeCount >= 2)
            g_cap.eyeCount = 0;
        const uint32_t eye = g_cap.eyeCount;
        if (g_cap.lastColorSrc == reinterpret_cast<uintptr_t>(src) && g_cap.eyeState != 0)
        {
            if (depth.tex) depth.tex->Release();
            dev->Release();
            return;
        }

        tl_internal = true;
        ctx->CopyResource(g_cap.color[eye], src);
        if (depth.tex)
        {
            // Full-resource copy only: D3D11 forbids partial copies of
            // depth-stencil resources. A double-wide depth goes into one
            // shared texture and the app samples the left/right halves.
            if (g_cap.depthDoubleWide)
                ctx->CopyResource(g_cap.depthWide, depth.tex);
            else
                ctx->CopyResource(g_cap.depth[eye], depth.tex);
        }
        tl_internal = false;
        if (depth.tex)
            depth.tex->Release();

        g_cap.lastColorSrc = reinterpret_cast<uintptr_t>(src);
        g_cap.eyeState |= (1u << eye);
        if (g_cap.eyeState == 0x3)
        {
            g_cap.frameIndex++;
            g_cap.eyeState = 0;
            g_cap.eyeCount = 0;
        }
        else
        {
            g_cap.eyeCount = eye + 1;
        }
        g_cap.lastCapture = ElapsedNow();
        PublishCaptureLocked();
        dev->Release();
    }

    void ResetEyeOrderIfSceneDepth(ID3D11Texture2D* tex)
    {
        std::lock_guard<std::mutex> lock(g_capMutex);
        if (g_cap.eyeW == 0)
            return;
        bool isFrameDepth = false;
        for (int i = 0; i < kMaxDepthCandidates; ++i)
        {
            const DepthCandidate& c = g_cap.depthCands[i];
            if (c.tex == tex && c.meta.height == g_cap.eyeH &&
                (c.meta.width == g_cap.eyeW * 2 || c.meta.width == g_cap.eyeW))
            {
                // A double-wide depth clear marks frame start; for per-eye
                // depth only reset after both eyes have been captured.
                if (c.meta.width == g_cap.eyeW * 2 || g_cap.eyeState == 0)
                    isFrameDepth = true;
                break;
            }
        }
        if (isFrameDepth)
        {
            g_cap.eyeCount = 0;
            g_cap.eyeState = 0;
            g_cap.lastColorSrc = 0;
        }
    }

    static bool Win32ProcessAlive(uint32_t pid)
    {
        if (pid == 0) return false;
        HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!p) return false;
        DWORD code = 0;
        const bool ok = GetExitCodeProcess(p, &code) && code == STILL_ACTIVE;
        CloseHandle(p);
        return ok;
    }

    static bool ExistingMmfOwnerAlive(const wchar_t* mmfName)
    {
        HANDLE h = OpenFileMappingW(FILE_MAP_READ, FALSE, mmfName);
        if (!h) return false;
        bool alive = false;
        const SharedGameHeader* view = static_cast<const SharedGameHeader*>(
            MapViewOfFile(h, FILE_MAP_READ, 0, 0, sizeof(SharedGameHeader)));
        if (view)
        {
            if (view->magic == SharedGameHeader::kMagic && view->processId != 0)
                alive = Win32ProcessAlive(view->processId);
            UnmapViewOfFile(view);
        }
        CloseHandle(h);
        return alive;
    }

    static bool g_mmfBusyLogged = false;
    static bool g_mmfStaleLogged = false;

    void EnsureDiscoveryMmf()
    {
        if (g_mmfView)
            return;
        wchar_t nameBuf[256]{};
        const DWORD nameLen = GetEnvironmentVariableW(L"VMT_GAME_CAPTURE_MMF", nameBuf, 256);
        const wchar_t* mmfName = (nameLen > 0 && nameLen < 256) ? nameBuf : SharedGameHeader::kMmfName;
        g_mmfHandle = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0,
            sizeof(SharedGameHeader), mmfName);
        const DWORD mapErr = GetLastError();
        if (!g_mmfHandle)
        {
            LogMsg("CreateFileMappingW failed: %u", mapErr);
            return;
        }
        if (mapErr == ERROR_ALREADY_EXISTS)
        {
            // Another hook instance owns the capture channel. If its game is
            // still running, never overwrite it; if the owner exited (stale
            // section still mapped by the app for a moment), CloseHandle here
            // and let StatsThread retry until the section disappears.
            CloseHandle(g_mmfHandle);
            g_mmfHandle = nullptr;
            const bool ownerAlive = ExistingMmfOwnerAlive(mmfName);
            if (ownerAlive)
            {
                if (!g_mmfBusyLogged)
                {
                    LogMsg("Capture MMF %ls is owned by another live game; waiting", mmfName);
                    g_mmfBusyLogged = true;
                }
                g_mmfStaleLogged = false;
            }
            else
            {
                if (!g_mmfStaleLogged)
                {
                    LogMsg("Capture MMF %ls is stale (previous game exited); retrying", mmfName);
                    g_mmfStaleLogged = true;
                }
                g_mmfBusyLogged = false;
            }
            return;
        }
        g_mmfView = static_cast<SharedGameHeader*>(
            MapViewOfFile(g_mmfHandle, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedGameHeader)));
        if (!g_mmfView)
        {
            LogMsg("MapViewOfFile failed: %u", GetLastError());
            CloseHandle(g_mmfHandle);
            g_mmfHandle = nullptr;
            return;
        }
        ZeroMemory(g_mmfView, sizeof(SharedGameHeader));
        g_mmfView->magic = SharedGameHeader::kMagic;
        g_mmfView->version = SharedGameHeader::kVersion;
        g_mmfView->processId = GetCurrentProcessId();
        g_mmfView->nearZ = 0.1f;
        g_mmfView->farZ = 100.0f;
        LogMsg("Discovery MMF created (PID=%u)", GetCurrentProcessId());
        g_mmfBusyLogged = false;
        g_mmfStaleLogged = false;
    }

    void RecordClear(ID3D11Texture2D* tex, const TexMeta& meta, DXGI_FORMAT dsvFmt, float depth, const char* how)
    {
        if (!tex || meta.width < kLargeDim || meta.height < kLargeDim)
            return;
        bool shouldLog = false;
        uint32_t count = 0;
        float first = depth, last = depth, mn = depth, mx = depth;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            DepthInfo& info = g_depthInfo[tex];
            if (info.clearCount == 0)
            {
                info.width = meta.width;
                info.height = meta.height;
                info.format = meta.format;
                info.miscFlags = meta.miscFlags;
                info.sharedHandle = meta.sharedHandle;
                info.dsvFormat = dsvFmt;
                info.firstClear = depth;
                info.minClear = depth;
                info.maxClear = depth;
            }
            if (info.clearCount == 0 || std::abs(info.lastClear - depth) > 0.0005f)
                shouldLog = true;
            info.lastClear = depth;
            info.dsvFormat = dsvFmt;
            info.minClear = std::min(info.minClear, depth);
            info.maxClear = std::max(info.maxClear, depth);
            ++info.clearCount;
            count = info.clearCount;
            first = info.firstClear;
            last = info.lastClear;
            mn = info.minClear;
            mx = info.maxClear;
        }
        if (shouldLog || count <= 2)
        {
            LogMsg("%s tex=%p %ux%u dsvFmt=%u texFmt=%u misc=0x%X handle=0x%llX depth=%.4f (first=%.4f last=%.4f min=%.4f max=%.4f clears=%u) thr=%u",
                how, tex, meta.width, meta.height, (uint32_t)dsvFmt, (uint32_t)meta.format, meta.miscFlags,
                (unsigned long long)meta.sharedHandle, depth, first, last, mn, mx, count, GetCurrentThreadId());
        }
    }

    void ReleaseState(CtxState& s)
    {
        if (s.color) { s.color->Release(); s.color = nullptr; }
        if (s.depth) { s.depth->Release(); s.depth = nullptr; }
        s.colorW = s.colorH = s.depthW = s.depthH = 0;
        s.colorFmt = s.depthFmt = DXGI_FORMAT_UNKNOWN;
    }

    void UpdateBinding(ID3D11DeviceContext* ctx, ID3D11Texture2D* newColor, const TexMeta* cm, DXGI_FORMAT rtvFmt,
        ID3D11Texture2D* newDepth, const TexMeta* dm, DXGI_FORMAT dsvFmt)
    {
        const double now = ElapsedNow();
        ID3D11Texture2D* oldColor = nullptr;
        ID3D11Texture2D* oldDepth = nullptr;
        uint32_t oldColorW = 0, oldColorH = 0, oldDepthW = 0, oldDepthH = 0;
        bool changed = false;
        const uint32_t cw = cm ? cm->width : 0, ch = cm ? cm->height : 0;
        const uint32_t dw = dm ? dm->width : 0, dh = dm ? dm->height : 0;

        {
            std::lock_guard<std::mutex> lock(g_mutex);

            const bool large = (cw >= kLargeDim && ch >= kLargeDim) || (dw >= kLargeDim && dh >= kLargeDim);
            if (large)
            {
                const uint64_t key = PairKey(newColor, newDepth);
                auto it = g_pairs.find(key);
                if (it == g_pairs.end())
                {
                    if (g_pairs.size() < kMaxPairLog)
                    {
                        PairInfo pi{};
                        pi.colorPtr = newColor;
                        pi.depthPtr = newDepth;
                        if (cm) pi.color = *cm;
                        if (dm) pi.depth = *dm;
                        pi.rtvFormat = rtvFmt;
                        pi.dsvFormat = dsvFmt;
                        pi.firstSeen = now;
                        pi.binds = 1;
                        pi.lastSeen = now;
                        pi.logged = true;
                        g_pairs.emplace(key, pi);
                        LogMsg("PAIR NEW key=%llX color=%p %ux%u rtvFmt=%u texFmt=%u misc=0x%X bind=0x%X usage=%u mips=%u arr=%u samples=%u handle=0x%llX | depth=%p %ux%u dsvFmt=%u texFmt=%u misc=0x%X bind=0x%X usage=%u mips=%u arr=%u samples=%u handle=0x%llX",
                            (unsigned long long)key,
                            newColor, cw, ch, (uint32_t)rtvFmt, cm ? (uint32_t)cm->format : 0u, cm ? cm->miscFlags : 0u, cm ? cm->bindFlags : 0u,
                            cm ? cm->usage : 0u, cm ? cm->mipLevels : 0u, cm ? cm->arraySize : 0u, cm ? cm->samples : 0u,
                            (unsigned long long)(cm ? cm->sharedHandle : 0),
                            newDepth, dw, dh, (uint32_t)dsvFmt, dm ? (uint32_t)dm->format : 0u, dm ? dm->miscFlags : 0u, dm ? dm->bindFlags : 0u,
                            dm ? dm->usage : 0u, dm ? dm->mipLevels : 0u, dm ? dm->arraySize : 0u, dm ? dm->samples : 0u,
                            (unsigned long long)(dm ? dm->sharedHandle : 0));
                    }
                }
                else
                {
                    it->second.binds++;
                    it->second.lastSeen = now;
                }
            }

            CtxState& st = g_contexts[ctx];
            const bool sameColor = st.color == newColor;
            const bool sameDepth = st.depth == newDepth;
            if (sameColor && sameDepth)
            {
                if (newColor) newColor->Release();
                if (newDepth) newDepth->Release();
                return;
            }

            oldColor = st.color;
            oldDepth = st.depth;
            oldColorW = st.colorW; oldColorH = st.colorH;
            oldDepthW = st.depthW; oldDepthH = st.depthH;

            st.color = newColor;
            st.depth = newDepth;
            st.colorW = cw; st.colorH = ch;
            st.colorFmt = cm ? cm->format : DXGI_FORMAT_UNKNOWN;
            st.depthW = dw; st.depthH = dh;
            st.depthFmt = dm ? dm->format : DXGI_FORMAT_UNKNOWN;

            const bool largeNew = (cw >= kLargeDim && ch >= kLargeDim) || (dw >= kLargeDim && dh >= kLargeDim);
            const bool largeOld = (oldColorW >= kLargeDim && oldColorH >= kLargeDim) || (oldDepthW >= kLargeDim && oldDepthH >= kLargeDim);
            if ((largeNew || largeOld) && g_seqCount.load(std::memory_order_relaxed) < kMaxSeqLog)
            {
                const uint32_t seq = g_seqCount.fetch_add(1, std::memory_order_relaxed) + 1;
                LogMsg("SEQ %04u t=%.3f thr=%u ctx=%p old=(%p %ux%u, %p %ux%u) new=(%p %ux%u rtvFmt=%u, %p %ux%u dsvFmt=%u)",
                    seq, now, GetCurrentThreadId(), ctx,
                    oldColor, oldColorW, oldColorH, oldDepth, oldDepthW, oldDepthH,
                    newColor, cw, ch, (uint32_t)rtvFmt, newDepth, dw, dh, (uint32_t)dsvFmt);
            }
            changed = true;
        }

        if (newDepth && dm)
            TrackSceneDepth(newDepth, *dm, now);

        if (!changed)
            return;

        if (TraceAllowed())
        {
            const uint32_t maxDim = std::max(std::max(cw, ch), std::max(std::max(dw, dh), std::max(std::max(oldColorW, oldColorH), std::max(oldDepthW, oldDepthH))));
            if (maxDim >= kTraceMinDim)
            {
                if (TraceReserve())
                {
                    char vp[220]{};
                    VpStr(ctx, vp, sizeof(vp));
                    LogMsg("TRACE %04u BIND thr=%u ctx=%p %s old=(%p %ux%u, %p %ux%u) new=(%p %ux%u rtvFmt=%u texFmt=%u bind=0x%X, %p %ux%u dsvFmt=%u texFmt=%u bind=0x%X)",
                        g_traceCount.load(), GetCurrentThreadId(), ctx, vp,
                        oldColor, oldColorW, oldColorH, oldDepth, oldDepthW, oldDepthH,
                        newColor, cw, ch, static_cast<uint32_t>(rtvFmt), cm ? static_cast<uint32_t>(cm->format) : 0u, cm ? cm->bindFlags : 0u,
                        newDepth, dw, dh, static_cast<uint32_t>(dsvFmt), dm ? static_cast<uint32_t>(dm->format) : 0u, dm ? dm->bindFlags : 0u);
                }
                if (newColor && cm)
                    DumpTex(ctx, newColor, *cm, "bind_color");
                if (newDepth && dm)
                    DumpTex(ctx, newDepth, *dm, "bind_depth");
            }
        }

        if (oldColor) oldColor->Release();
        if (oldDepth) oldDepth->Release();
    }

    void STDMETHODCALLTYPE Hooked_OMSetRenderTargets(
        ID3D11DeviceContext* ctx, UINT numViews, ID3D11RenderTargetView* const* rtvs, ID3D11DepthStencilView* dsv)
    {
        const FnOMSetRenderTargets orig = g_omSetRenderTargets.Resolve(ctx, 33);
        if (!orig)
            return;

        TexMeta cm{}, dm{};
        ID3D11Texture2D* color = nullptr;
        DXGI_FORMAT rtvFmt = DXGI_FORMAT_UNKNOWN;
        if (numViews > 0 && rtvs && rtvs[0])
        {
            color = ViewTexture(rtvs[0], &cm);
            rtvFmt = RtvFormat(rtvs[0]);
        }
        ID3D11Texture2D* depth = ViewTexture(dsv, &dm);
        const DXGI_FORMAT dsvFmt = DsvFormat(dsv);

        tl_internal = true;
        orig(ctx, numViews, rtvs, dsv);
        tl_internal = false;

        if (g_running && demand.active())
            UpdateBinding(ctx, color, color ? &cm : nullptr, rtvFmt, depth, depth ? &dm : nullptr, dsvFmt);
        else
        {
            if (color) color->Release();
            if (depth) depth->Release();
        }
    }

    void STDMETHODCALLTYPE Hooked_OMSetRenderTargetsAndUAVs(
        ID3D11DeviceContext* ctx, UINT numRtv, ID3D11RenderTargetView* const* rtvs, ID3D11DepthStencilView* dsv,
        UINT uavStart, UINT numUav, ID3D11UnorderedAccessView* const* uavs, const UINT* initialCounts)
    {
        const FnOMSetRenderTargetsAndUAVs orig = g_omSetRenderTargetsAndUAVs.Resolve(ctx, 34);
        if (!orig)
            return;

        if (numRtv == D3D11_KEEP_RENDER_TARGETS_AND_DEPTH_STENCIL)
        {
            tl_internal = true;
            orig(ctx, numRtv, rtvs, dsv, uavStart, numUav, uavs, initialCounts);
            tl_internal = false;
            return;
        }

        TexMeta cm{}, dm{};
        ID3D11Texture2D* color = nullptr;
        DXGI_FORMAT rtvFmt = DXGI_FORMAT_UNKNOWN;
        if (numRtv > 0 && rtvs && rtvs[0])
        {
            color = ViewTexture(rtvs[0], &cm);
            rtvFmt = RtvFormat(rtvs[0]);
        }
        ID3D11Texture2D* depth = ViewTexture(dsv, &dm);
        const DXGI_FORMAT dsvFmt = DsvFormat(dsv);

        tl_internal = true;
        orig(ctx, numRtv, rtvs, dsv, uavStart, numUav, uavs, initialCounts);
        tl_internal = false;

        if (g_running && demand.active())
            UpdateBinding(ctx, color, color ? &cm : nullptr, rtvFmt, depth, depth ? &dm : nullptr, dsvFmt);
        else
        {
            if (color) color->Release();
            if (depth) depth->Release();
        }
    }

    void STDMETHODCALLTYPE Hooked_ClearDepthStencilView(
        ID3D11DeviceContext* ctx, ID3D11DepthStencilView* dsv, UINT flags, FLOAT depth, UINT8 stencil)
    {
        const FnClearDepthStencilView orig = g_clearDepthStencilView.Resolve(ctx, 53);
        if (!orig)
            return;

        if (g_running && demand.active() && dsv && !tl_internal)
        {
            TexMeta meta{};
            ID3D11Texture2D* tex = ViewTexture(dsv, &meta);
            if (tex)
            {
                const DXGI_FORMAT dsvFmt = DsvFormat(dsv);
                if (flags & D3D11_CLEAR_DEPTH)
                {
                    RecordClear(tex, meta, dsvFmt, depth, "ClearDepthStencilView");
                    ResetEyeOrderIfSceneDepth(tex);
                }
                if (TraceAllowed() && (meta.width >= kTraceMinDim || meta.height >= kTraceMinDim))
                {
                    if (TraceReserve())
                    {
                        char vp[220]{};
                        VpStr(ctx, vp, sizeof(vp));
                        LogMsg("TRACE %04u CLEAR thr=%u ctx=%p %s tex=%p %ux%u dsvFmt=%u texFmt=%u flags=0x%X depth=%.5f stencil=%u",
                            g_traceCount.load(), GetCurrentThreadId(), ctx, vp, tex, meta.width, meta.height,
                            static_cast<uint32_t>(dsvFmt), static_cast<uint32_t>(meta.format), flags, depth, static_cast<unsigned>(stencil));
                    }
                    DumpTex(ctx, tex, meta, "predepth");
                    ID3D11RenderTargetView* rtv = nullptr;
                    {
                        const bool prevInternal = tl_internal;
                        tl_internal = true;
                        ctx->OMGetRenderTargets(1, &rtv, nullptr);
                        tl_internal = prevInternal;
                    }
                    if (rtv)
                    {
                        TexMeta cm{};
                        ID3D11Texture2D* ct = ViewTexture(rtv, &cm);
                        if (ct)
                        {
                            DumpTex(ctx, ct, cm, "clr_color");
                            ct->Release();
                        }
                        rtv->Release();
                    }
                }
                tex->Release();
            }
        }
        tl_internal = true;
        orig(ctx, dsv, flags, depth, stencil);
        tl_internal = false;
    }

    void STDMETHODCALLTYPE Hooked_ClearView(
        ID3D11DeviceContext1* ctx, ID3D11View* view, const FLOAT color[4], UINT numRects, const D3D11_RECT* rects)
    {
        const FnClearView orig = g_clearView.Resolve(reinterpret_cast<ID3D11DeviceContext*>(ctx), 132);
        if (!orig)
            return;
        if (g_running && demand.active() && view && !tl_internal && color)
        {
            ID3D11DepthStencilView* dsv = nullptr;
            if (SUCCEEDED(view->QueryInterface(__uuidof(ID3D11DepthStencilView), reinterpret_cast<void**>(&dsv))) && dsv)
            {
                TexMeta meta{};
                ID3D11Texture2D* tex = ViewTexture(dsv, &meta);
                if (tex)
                {
                    RecordClear(tex, meta, DsvFormat(dsv), color[0], "ClearView(DSV)");
                    tex->Release();
                }
                dsv->Release();
            }
        }
        tl_internal = true;
        orig(ctx, view, color, numRects, rects);
        tl_internal = false;
    }

    void STDMETHODCALLTYPE Hooked_ClearRenderTargetView(
        ID3D11DeviceContext* ctx, ID3D11RenderTargetView* rtv, const FLOAT color[4])
    {
        const FnClearRenderTargetView orig = g_clearRenderTargetView.Resolve(ctx, 50);
        if (!orig)
            return;
        tl_internal = true;
        orig(ctx, rtv, color);
        tl_internal = false;
    }

    void STDMETHODCALLTYPE Hooked_ClearState(ID3D11DeviceContext* ctx)
    {
        const FnClearState orig = g_clearState.Resolve(ctx, 110);
        if (!orig)
            return;
        if (g_running && demand.active())
        {
            ID3D11Texture2D* oldColor = nullptr;
            ID3D11Texture2D* oldDepth = nullptr;
            {
                std::lock_guard<std::mutex> lock(g_mutex);
                auto it = g_contexts.find(ctx);
                if (it != g_contexts.end())
                {
                    oldColor = it->second.color;
                    oldDepth = it->second.depth;
                    it->second.color = nullptr;
                    it->second.depth = nullptr;
                    it->second.colorW = it->second.colorH = it->second.depthW = it->second.depthH = 0;
                    it->second.colorFmt = it->second.depthFmt = DXGI_FORMAT_UNKNOWN;
                }
            }
            if (oldColor) oldColor->Release();
            if (oldDepth) oldDepth->Release();
        }
        tl_internal = true;
        orig(ctx);
        tl_internal = false;
    }

    void LogCopy(const char* kind, ID3D11Texture2D* src, ID3D11Texture2D* dst, uint64_t key, const TexMeta& sm, const TexMeta& dm,
        UINT srcSub, UINT dstSub, UINT srcX, UINT srcY, UINT dstX, UINT dstY, DXGI_FORMAT fmt)
    {
        if (!g_running || !src || !dst)
            return;
        if (sm.width < kLargeDim || sm.height < kLargeDim)
            return;
        bool first = false;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            first = g_loggedCopyKeys.insert(key).second && g_loggedCopyKeys.size() <= 500;
        }
        if (!first)
            return;
        if (fmt != DXGI_FORMAT_UNKNOWN)
            LogMsg("%s src=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u (%u,%u) -> dst=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u (%u,%u) format=%u thr=%u",
                kind, src, sm.width, sm.height, (uint32_t)sm.format, sm.miscFlags, sm.bindFlags, (unsigned long long)sm.sharedHandle, srcSub, srcX, srcY,
                dst, dm.width, dm.height, (uint32_t)dm.format, dm.miscFlags, dm.bindFlags, (unsigned long long)dm.sharedHandle, dstSub, dstX, dstY,
                (uint32_t)fmt, GetCurrentThreadId());
        else
            LogMsg("%s src=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u -> dst=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u thr=%u",
                kind, src, sm.width, sm.height, (uint32_t)sm.format, sm.miscFlags, sm.bindFlags, (unsigned long long)sm.sharedHandle, srcSub,
                dst, dm.width, dm.height, (uint32_t)dm.format, dm.miscFlags, dm.bindFlags, (unsigned long long)dm.sharedHandle, dstSub, GetCurrentThreadId());
    }

    void TraceCopy(ID3D11DeviceContext* ctx, const char* kind, ID3D11Texture2D* sd, ID3D11Texture2D* dd,
        const TexMeta& sm, const TexMeta& dm, UINT srcSub, UINT dstSub)
    {
        if (!g_running.load() || !TraceAllowed())
            return;
        if (std::max(sm.width, sm.height) < kTraceMinDim && std::max(dm.width, dm.height) < kTraceMinDim)
            return;
        if (TraceReserve())
        {
            LogMsg("TRACE %04u COPY %s thr=%u ctx=%p src=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u -> dst=%p %ux%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX sub=%u",
                g_traceCount.load(), kind, GetCurrentThreadId(), ctx,
                sd, sm.width, sm.height, static_cast<uint32_t>(sm.format), sm.miscFlags, sm.bindFlags,
                static_cast<unsigned long long>(sm.sharedHandle), srcSub,
                dd, dm.width, dm.height, static_cast<uint32_t>(dm.format), dm.miscFlags, dm.bindFlags,
                static_cast<unsigned long long>(dm.sharedHandle), dstSub);
        }
        DumpTex(ctx, sd, sm, "copysrc");
    }

    void STDMETHODCALLTYPE Hooked_CopyResource(ID3D11DeviceContext* ctx, ID3D11Resource* dst, ID3D11Resource* src)
    {
        const FnCopyResource orig = g_copyResource.Resolve(ctx, 47);
        if (!orig)
            return;
        if (g_running && demand.active() && !tl_internal && src && dst)
        {
            TexMeta sm{}, dm{};
            ID3D11Texture2D* sd = nullptr;
            ID3D11Texture2D* dd = nullptr;
            if (SUCCEEDED(src->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&sd))) && sd)
            {
                if (SUCCEEDED(dst->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&dd))) && dd)
                {
                    sm = MetaFromTexture(sd);
                    dm = MetaFromTexture(dd);
                    LogCopy("CopyResource", sd, dd, CopyKey(sd, dd, 0x47), sm, dm, 0, 0, 0, 0, 0, 0, DXGI_FORMAT_UNKNOWN);
                    TraceCopy(ctx, "CopyResource", sd, dd, sm, dm, 0, 0);
                }
            }
            if (sd) sd->Release();
            if (dd) dd->Release();
        }
        tl_internal = true;
        orig(ctx, dst, src);
        tl_internal = false;
    }

    void STDMETHODCALLTYPE Hooked_CopySubresourceRegion(
        ID3D11DeviceContext* ctx, ID3D11Resource* dst, UINT dstSub, UINT dstX, UINT dstY, UINT dstZ,
        ID3D11Resource* src, UINT srcSub, const D3D11_BOX* box)
    {
        const FnCopySubresourceRegion orig = g_copySubresourceRegion.Resolve(ctx, 46);
        if (!orig)
            return;
        if (g_running && demand.active() && !tl_internal && src && dst)
        {
            TexMeta sm{}, dm{};
            ID3D11Texture2D* sd = nullptr;
            ID3D11Texture2D* dd = nullptr;
            if (SUCCEEDED(src->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&sd))) && sd)
            {
                if (SUCCEEDED(dst->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&dd))) && dd)
                {
                    sm = MetaFromTexture(sd);
                    dm = MetaFromTexture(dd);
                    LogCopy("CopySubresourceRegion", sd, dd, CopyKey(sd, dd, ((uint64_t)srcSub << 32) | dstSub), sm, dm,
                        srcSub, dstSub, box ? box->left : 0, box ? box->top : 0, dstX, dstY, DXGI_FORMAT_UNKNOWN);
                    TraceCopy(ctx, "CopySubresourceRegion", sd, dd, sm, dm, srcSub, dstSub);

                    // A per-eye color texture being copied into a shared texture is
                    // the VR submission path. Capture the source as the final eye
                    // image, paired with the current stereo scene depth.
                    const UINT sharedFlags = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX |
                        D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
                    if ((dm.miscFlags & sharedFlags) && sm.width >= 256 && sm.height >= 256 &&
                        dm.width == sm.width && dm.height == sm.height)
                    {
                        CaptureEyeColor(ctx, sd, sm);
                    }
                }
            }
            if (sd) sd->Release();
            if (dd) dd->Release();
        }
        tl_internal = true;
        orig(ctx, dst, dstSub, dstX, dstY, dstZ, src, srcSub, box);
        tl_internal = false;
    }

    void STDMETHODCALLTYPE Hooked_ResolveSubresource(
        ID3D11DeviceContext* ctx, ID3D11Resource* dst, UINT dstSub, ID3D11Resource* src, UINT srcSub, DXGI_FORMAT format)
    {
        const FnResolveSubresource orig = g_resolveSubresource.Resolve(ctx, 57);
        if (!orig)
            return;
        if (g_running && demand.active() && !tl_internal && src && dst)
        {
            TexMeta sm{}, dm{};
            ID3D11Texture2D* sd = nullptr;
            ID3D11Texture2D* dd = nullptr;
            if (SUCCEEDED(src->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&sd))) && sd)
            {
                if (SUCCEEDED(dst->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&dd))) && dd)
                {
                    sm = MetaFromTexture(sd);
                    dm = MetaFromTexture(dd);
                    LogCopy("ResolveSubresource", sd, dd, CopyKey(sd, dd, ((uint64_t)srcSub << 32) | dstSub ^ 0x57), sm, dm,
                        srcSub, dstSub, 0, 0, 0, 0, format);
                    TraceCopy(ctx, "ResolveSubresource", sd, dd, sm, dm, srcSub, dstSub);
                }
            }
            if (sd) sd->Release();
            if (dd) dd->Release();
        }
        tl_internal = true;
        orig(ctx, dst, dstSub, src, srcSub, format);
        tl_internal = false;
    }

    // Track buffers mapped by the game so Unmap can inspect their contents
    // (constant buffers are usually updated with Map WRITE_DISCARD / Unmap).
    struct MappedBuf
    {
        ID3D11Resource* res = nullptr;
        UINT sub = 0;
        UINT bytes = 0;
        const void* data = nullptr;
    };
    thread_local MappedBuf tl_maps[8];
    thread_local int tl_mapCount = 0;

    void TrackMappedBuffer(ID3D11Resource* res, UINT sub, const void* data)
    {
        if (!res || !data || !g_haveCapture.load(std::memory_order_relaxed))
            return;
        ID3D11Buffer* buf = nullptr;
        if (FAILED(res->QueryInterface(__uuidof(ID3D11Buffer), reinterpret_cast<void**>(&buf))) || !buf)
            return;
        D3D11_BUFFER_DESC d{};
        buf->GetDesc(&d);
        buf->Release();
        if (d.ByteWidth < 64 || d.ByteWidth > 65536)
            return;
        for (int i = 0; i < tl_mapCount; ++i)
        {
            if (tl_maps[i].res == res && tl_maps[i].sub == sub)
            {
                tl_maps[i].bytes = std::min<UINT>(d.ByteWidth, 4096u);
                tl_maps[i].data = data;
                return;
            }
        }
        if (tl_mapCount >= 8) return;
        tl_maps[tl_mapCount++] = MappedBuf{ res, sub, std::min<UINT>(d.ByteWidth, 4096u), data };
    }

    HRESULT STDMETHODCALLTYPE Hooked_Map(ID3D11DeviceContext* ctx, ID3D11Resource* res, UINT sub,
        D3D11_MAP mapType, UINT mapFlags, D3D11_MAPPED_SUBRESOURCE* mapped)
    {
        const FnMap orig = g_map.Resolve(ctx, 14);
        if (!orig) return E_FAIL;
        const bool prevInternal = tl_internal;
        tl_internal = true;
        HRESULT hr = orig(ctx, res, sub, mapType, mapFlags, mapped);
        tl_internal = prevInternal;
        if (SUCCEEDED(hr) && g_running && demand.active() && !prevInternal && mapped && mapped->pData)
            TrackMappedBuffer(res, sub, mapped->pData);
        return hr;
    }

    void STDMETHODCALLTYPE Hooked_Unmap(ID3D11DeviceContext* ctx, ID3D11Resource* res, UINT sub)
    {
        const FnUnmap orig = g_unmap.Resolve(ctx, 15);
        if (!orig) return;
        if (g_running && demand.active() && !tl_internal)
        {
            for (int i = 0; i < tl_mapCount; ++i)
            {
                if (tl_maps[i].res == res && tl_maps[i].sub == sub)
                {
                    const void* data = tl_maps[i].data;
                    const UINT bytes = tl_maps[i].bytes;
                    tl_maps[i] = tl_maps[--tl_mapCount];
                    ScanProjection(data, bytes);
                    break;
                }
            }
        }
        const bool prevInternal = tl_internal;
        tl_internal = true;
        orig(ctx, res, sub);
        tl_internal = prevInternal;
    }

    void STDMETHODCALLTYPE Hooked_UpdateSubresource(ID3D11DeviceContext* ctx, ID3D11Resource* res, UINT sub,
        const D3D11_BOX* box, const void* data, UINT rowPitch, UINT depthPitch)
    {
        const FnUpdateSubresource orig = g_updateSubresource.Resolve(ctx, 48);
        if (!orig) return;
        if (g_running && demand.active() && !tl_internal && res && data && sub == 0 && g_haveCapture.load(std::memory_order_relaxed))
        {
            ID3D11Buffer* buf = nullptr;
            if (SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Buffer), reinterpret_cast<void**>(&buf))) && buf)
            {
                D3D11_BUFFER_DESC d{};
                buf->GetDesc(&d);
                buf->Release();
                if (d.ByteWidth >= 64)
                    ScanProjection(data, std::min<UINT>(d.ByteWidth, 4096u));
            }
        }
        const bool prevInternal = tl_internal;
        tl_internal = true;
        orig(ctx, res, sub, box, data, rowPitch, depthPitch);
        tl_internal = prevInternal;
    }

    DWORD WINAPI StatsThread(LPVOID)
    {
        while (g_running.load())
        {
            Sleep(2000);
            if (!g_running.load())
                break;
            if (!g_mmfView)
                EnsureDiscoveryMmf();
            const double now = ElapsedNow();

            struct Snapshot
            {
                uint64_t key;
                PairInfo info;
                uint64_t delta;
                DepthInfo depthInfo{};
                bool hasDepthInfo = false;
            };
            std::vector<Snapshot> active;
            {
                std::lock_guard<std::mutex> lock(g_mutex);
                for (auto& kv : g_pairs)
                {
                    PairInfo& pi = kv.second;
                    if (now - pi.lastSeen > 2.5)
                    {
                        pi.prevBinds = pi.binds;
                        continue;
                    }
                    Snapshot s{};
                    s.key = kv.first;
                    s.info = pi;
                    s.delta = pi.binds - pi.prevBinds;
                    pi.prevBinds = pi.binds;
                    if (pi.depthPtr)
                    {
                        auto dit = g_depthInfo.find(static_cast<ID3D11Texture2D*>(pi.depthPtr));
                        if (dit != g_depthInfo.end())
                        {
                            s.depthInfo = dit->second;
                            s.hasDepthInfo = true;
                        }
                    }
                    active.push_back(s);
                }
            }
            std::sort(active.begin(), active.end(), [](const Snapshot& a, const Snapshot& b) {
                if (a.delta != b.delta) return a.delta > b.delta;
                return a.info.lastSeen > b.info.lastSeen;
            });
            LogMsg("=== STATS t=%.3f active=%zu ===", now, active.size());
            const size_t limit = std::min<size_t>(active.size(), 14);
            for (size_t i = 0; i < limit; ++i)
            {
                const Snapshot& s = active[i];
                const PairInfo& p = s.info;
                LogMsg("STATS %zu key=%llX binds=+%llu total=%llu lastAge=%.2f color=%p %ux%u rtvFmt=%u texFmt=%u misc=0x%X bind=0x%X mips=%u arr=%u samples=%u handle=0x%llX | depth=%p %ux%u dsvFmt=%u texFmt=%u misc=0x%X bind=0x%X handle=0x%llX clearCnt=%u clearLast=%.4f clearRange=[%.3f..%.3f]",
                    i, (unsigned long long)s.key, (unsigned long long)s.delta, (unsigned long long)p.binds,
                    now - p.lastSeen,
                    p.colorPtr, p.color.width, p.color.height, (uint32_t)p.rtvFormat, (uint32_t)p.color.format, p.color.miscFlags, p.color.bindFlags,
                    p.color.mipLevels, p.color.arraySize, p.color.samples, (unsigned long long)p.color.sharedHandle,
                    p.depthPtr, p.depth.width, p.depth.height, (uint32_t)p.dsvFormat, (uint32_t)p.depth.format, p.depth.miscFlags, p.depth.bindFlags,
                    (unsigned long long)p.depth.sharedHandle,
                    s.hasDepthInfo ? s.depthInfo.clearCount : 0u,
                    s.hasDepthInfo ? s.depthInfo.lastClear : -1.0f,
                    s.hasDepthInfo ? s.depthInfo.minClear : -1.0f,
                    s.hasDepthInfo ? s.depthInfo.maxClear : -1.0f);
            }
        }
        return 0;
    }

    void HookContextVtable(const char* label, ID3D11DeviceContext* ctx)
    {
        if (!ctx) return;
        void** vtable = *reinterpret_cast<void***>(ctx);
        LogMsg("Hooking %s context vtable=%p", label, vtable);
        g_omSetRenderTargets.Install("OMSetRenderTargets", vtable[33], reinterpret_cast<void*>(&Hooked_OMSetRenderTargets));
        g_omSetRenderTargetsAndUAVs.Install("OMSetRenderTargetsAndUAVs", vtable[34], reinterpret_cast<void*>(&Hooked_OMSetRenderTargetsAndUAVs));
        g_clearDepthStencilView.Install("ClearDepthStencilView", vtable[53], reinterpret_cast<void*>(&Hooked_ClearDepthStencilView));
        g_clearRenderTargetView.Install("ClearRenderTargetView", vtable[50], reinterpret_cast<void*>(&Hooked_ClearRenderTargetView));
        g_clearState.Install("ClearState", vtable[110], reinterpret_cast<void*>(&Hooked_ClearState));
        g_copyResource.Install("CopyResource", vtable[47], reinterpret_cast<void*>(&Hooked_CopyResource));
        g_copySubresourceRegion.Install("CopySubresourceRegion", vtable[46], reinterpret_cast<void*>(&Hooked_CopySubresourceRegion));
        g_resolveSubresource.Install("ResolveSubresource", vtable[57], reinterpret_cast<void*>(&Hooked_ResolveSubresource));
        g_map.Install("Map", vtable[14], reinterpret_cast<void*>(&Hooked_Map));
        g_unmap.Install("Unmap", vtable[15], reinterpret_cast<void*>(&Hooked_Unmap));
        g_updateSubresource.Install("UpdateSubresource", vtable[48], reinterpret_cast<void*>(&Hooked_UpdateSubresource));

        ID3D11DeviceContext1* ctx1 = nullptr;
        if (SUCCEEDED(ctx->QueryInterface(__uuidof(ID3D11DeviceContext1), reinterpret_cast<void**>(&ctx1))) && ctx1)
        {
            void** vt1 = *reinterpret_cast<void***>(ctx1);
            g_clearView.Install("ClearView", vt1[132], reinterpret_cast<void*>(&Hooked_ClearView));
            ctx1->Release();
        }
    }

    DWORD WINAPI TriggerThread(LPVOID)
    {
        wchar_t tempPath[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempPath);
        wchar_t flag[MAX_PATH]{};
        swprintf_s(flag, L"%svmt_trace_start.flag", tempPath);
        bool active = false;
        while (g_running.load())
        {
            const bool exists = GetFileAttributesW(flag) != INVALID_FILE_ATTRIBUTES;
            if (exists && !active)
            {
                g_traceStartMs.store(static_cast<int64_t>(ElapsedNow() * 1000.0), std::memory_order_relaxed);
                g_traceCount.store(0, std::memory_order_relaxed);
                {
                    std::lock_guard<std::mutex> lock(g_dumpMutex);
                    g_dumpedTextures.clear();
                }
                g_traceGo.store(true, std::memory_order_relaxed);
                active = true;
                LogMsg("TRACE START t=%.3f (window %.1fs, cap %u)", ElapsedNow(), kTraceDuration, kTraceCap);
            }
            else if (!exists && active)
            {
                g_traceGo.store(false, std::memory_order_relaxed);
                active = false;
                LogMsg("TRACE FLAG REMOVED t=%.3f count=%u dumps=%zu", ElapsedNow(), g_traceCount.load(), g_dumpedTextures.size());
            }
            Sleep(150);
        }
        return 0;
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        demand.init(1);
        wchar_t mutexName[64]{};
        swprintf_s(mutexName, L"Local\\VMT_GameHook_Instance_%u", GetCurrentProcessId());
        g_instanceMutex = CreateMutexW(nullptr, TRUE, mutexName);
        if (g_instanceMutex && GetLastError() == ERROR_ALREADY_EXISTS)
        {
            LogMsg("GameCaptureHook already active in PID %u; duplicate load skipped", GetCurrentProcessId());
            CloseHandle(g_instanceMutex);
            g_instanceMutex = nullptr;
            return 0;
        }
        g_startTime = Clock::now();
        g_active = true;
        LogMsg("GameCaptureHook attached to PID %u", GetCurrentProcessId());
        EnsureDiscoveryMmf();

        const MH_STATUS mh = MH_Initialize();
        if (mh != MH_OK)
        {
            LogMsg("MH_Initialize failed: %d", (int)mh);
            return 1;
        }

        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        ID3D11Device* devMT = nullptr;
        ID3D11DeviceContext* ctxMT = nullptr;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
            &fl, 1, D3D11_SDK_VERSION, &devMT, nullptr, &ctxMT);
        if (SUCCEEDED(hr) && devMT && ctxMT)
        {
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
            &fl, 1, D3D11_SDK_VERSION, &devST, nullptr, &ctxST)) && devST && ctxST)
        {
            HookContextVtable("ST", ctxST);
        }
        if (ctxST) ctxST->Release();
        if (devST) devST->Release();

        const MH_STATUS en = MH_EnableHook(MH_ALL_HOOKS);
        LogMsg("D3D11 hooks enabled (status=%d %s)", (int)en, MH_StatusToString(en));

        HANDLE stats = CreateThread(nullptr, 0, StatsThread, nullptr, 0, nullptr);
        if (stats) CloseHandle(stats);
        HANDLE trigger = CreateThread(nullptr, 0, TriggerThread, nullptr, 0, nullptr);
        if (trigger) CloseHandle(trigger);
        return 0;
    }
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
        HANDLE t = CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        if (!g_active.exchange(false))
            return TRUE;
        g_running = false;
        MH_DisableHook(MH_ALL_HOOKS);
        MH_Uninitialize();
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            for (auto& kv : g_contexts)
                ReleaseState(kv.second);
            g_contexts.clear();
        }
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
