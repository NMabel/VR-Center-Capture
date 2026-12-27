#include "CaptureDemand.h"
// Local smoke test for GameCaptureHook.dll. Loads the hook in-process, creates a
// real D3D11 device with a large render target + depth target, and exercises the
// hooked context paths (immediate + deferred) without any game process.

#include <windows.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <cmath>
#include <cstdio>
#include <cwchar>
#include <string>

#include "SharedGameHeader.h"

static int g_failures = 0;

static void Check(HRESULT hr, const char* what)
{
    if (FAILED(hr))
    {
        std::printf("FAIL: %s hr=0x%08X\n", what, static_cast<unsigned>(hr));
        ++g_failures;
    }
    else
    {
        std::printf("OK:   %s\n", what);
    }
}

// Validates the capture engine's core GPU operation without loading the hook:
// copy the double-wide R32_TYPELESS scene depth texture into one shared
// R32_TYPELESS shared texture (full resource copy; partial copies of
// depth-stencil resources are not supported by D3D11), then read it back.
static int RunDepthShareTest()
{
    const UINT eyeW = 1024, eyeH = 512;
    const UINT dw = eyeW * 2, dh = eyeH;

    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1,
        D3D11_SDK_VERSION, &dev, nullptr, &ctx), "depthshare: D3D11CreateDevice");
    if (!dev || !ctx) return 1;

    // Source: a default depth texture (R32_TYPELESS / D32_FLOAT view).
    D3D11_TEXTURE2D_DESC dd{};
    dd.Width = dw; dd.Height = dh; dd.MipLevels = 1; dd.ArraySize = 1;
    dd.Format = DXGI_FORMAT_R32_TYPELESS; dd.SampleDesc.Count = 1;
    dd.Usage = D3D11_USAGE_DEFAULT;
    dd.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
    ID3D11Texture2D* src = nullptr;
    Check(dev->CreateTexture2D(&dd, nullptr, &src), "depthshare: CreateTexture2D(src depth)");

    // Fill the source depth with a known value (uniform) so we can tell whether
    // the depth->shared copy itself works, independent of staging uploads.
    const float kClear = 0.25f;
    D3D11_DEPTH_STENCIL_VIEW_DESC svd{};
    svd.Format = DXGI_FORMAT_D32_FLOAT;
    svd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
    ID3D11DepthStencilView* sdv = nullptr;
    Check(dev->CreateDepthStencilView(src, &svd, &sdv), "depthshare: CreateDepthStencilView(src)");
    if (sdv)
    {
        ctx->ClearDepthStencilView(sdv, D3D11_CLEAR_DEPTH, kClear, 0);
        sdv->Release();
    }
    D3D11_TEXTURE2D_DESC sd = dd;
    sd.Format = DXGI_FORMAT_R32_FLOAT; // non-typeless staging for readback
    sd.Usage = D3D11_USAGE_STAGING;
    sd.BindFlags = 0;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    // Verify the source depth actually holds kClear before testing the copy.
    {
        ID3D11Texture2D* rb0 = nullptr;
        if (SUCCEEDED(dev->CreateTexture2D(&sd, nullptr, &rb0)) && rb0)
        {
            ctx->CopyResource(rb0, src);
            D3D11_MAPPED_SUBRESOURCE m{};
            if (SUCCEEDED(ctx->Map(rb0, 0, D3D11_MAP_READ, 0, &m)))
            {
                const float v = *reinterpret_cast<const float*>(m.pData);
                std::printf("%s: source depth first=%g (expect %g)\n",
                    std::abs(v - kClear) < 1e-6f ? "OK:  " : "FAIL:", v, kClear);
                if (std::abs(v - kClear) >= 1e-6f) ++g_failures;
                ctx->Unmap(rb0, 0);
            }
            else { std::printf("FAIL: map source readback\n"); ++g_failures; }
            rb0->Release();
        }
    }

    // One shared double-wide depth texture with SRV support.
    ID3D11Texture2D* shared = nullptr;
    {
        D3D11_TEXTURE2D_DESC s = dd;
        s.MiscFlags = D3D11_RESOURCE_MISC_SHARED;
        Check(dev->CreateTexture2D(&s, nullptr, &shared), "depthshare: CreateTexture2D(shared)");
    }

    if (shared)
    {
        ctx->CopyResource(shared, src);
        ctx->Flush();

        ID3D11Texture2D* rb = nullptr;
        D3D11_TEXTURE2D_DESC r = sd;
        if (SUCCEEDED(dev->CreateTexture2D(&r, nullptr, &rb)) && rb)
        {
            ctx->CopyResource(rb, shared);
            D3D11_MAPPED_SUBRESOURCE m{};
            if (SUCCEEDED(ctx->Map(rb, 0, D3D11_MAP_READ, 0, &m)))
            {
                const float* row0 = reinterpret_cast<const float*>(m.pData);
                const float* lastRow = reinterpret_cast<const float*>(
                    static_cast<const uint8_t*>(m.pData) + static_cast<size_t>(dh - 1) * m.RowPitch);
                // Check left edge, right half start, right edge of first + last rows.
                const bool ok = std::abs(row0[0] - kClear) < 1e-6f &&
                    std::abs(row0[eyeW] - kClear) < 1e-6f &&
                    std::abs(row0[dw - 1] - kClear) < 1e-6f &&
                    std::abs(lastRow[0] - kClear) < 1e-6f &&
                    std::abs(lastRow[dw - 1] - kClear) < 1e-6f;
                std::printf("%s: shared first=[%g,%g] last=%g (expect %g) pitch=%u\n",
                    ok ? "OK:  " : "FAIL:", row0[0], row0[eyeW], lastRow[dw - 1], kClear, m.RowPitch);
                if (!ok) ++g_failures;
                ctx->Unmap(rb, 0);
            }
            else { std::printf("FAIL: map shared readback\n"); ++g_failures; }
            rb->Release();
        }
        IDXGIResource* xr = nullptr;
        HANDLE h = nullptr;
        if (SUCCEEDED(shared->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(&xr))) && xr)
        {
            const bool got = SUCCEEDED(xr->GetSharedHandle(&h)) && h != nullptr;
            std::printf("%s: shared handle=%p\n", got ? "OK:  " : "FAIL:", h);
            if (!got) ++g_failures;
            xr->Release();
        }

        // The app opens the shared handle on its own device; validate that an
        // OpenSharedResource on this device reads the copied depth back.
        if (h)
        {
            ID3D11Device* dev2 = nullptr;
            ID3D11DeviceContext* ctx2 = nullptr;
            D3D_FEATURE_LEVEL fl2 = D3D_FEATURE_LEVEL_11_0;
            HRESULT hr2 = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl2, 1,
                D3D11_SDK_VERSION, &dev2, nullptr, &ctx2);
            Check(hr2, "depthshare: CreateDevice(app)");
            ID3D11Texture2D* opened = nullptr;
            HRESULT ohr = E_FAIL;
            if (dev2)
                ohr = dev2->OpenSharedResource(h, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&opened));
            std::printf("%s: OpenSharedResource hr=0x%08X\n", SUCCEEDED(ohr) ? "OK:  " : "FAIL:",
                static_cast<unsigned>(ohr));
            if (SUCCEEDED(ohr) && opened)
            {
                ID3D11Texture2D* rb2 = nullptr;
                D3D11_TEXTURE2D_DESC r2 = sd;
                if (SUCCEEDED(dev2->CreateTexture2D(&r2, nullptr, &rb2)) && rb2)
                {
                    ctx2->CopyResource(rb2, opened);
                    D3D11_MAPPED_SUBRESOURCE m2{};
                    if (SUCCEEDED(ctx2->Map(rb2, 0, D3D11_MAP_READ, 0, &m2)))
                    {
                        const float* r0 = reinterpret_cast<const float*>(m2.pData);
                        const bool ok2 = std::abs(r0[0] - kClear) < 1e-6f && std::abs(r0[eyeW] - kClear) < 1e-6f;
                        std::printf("%s: opened depth first=[%g,%g] (expect %g)\n",
                            ok2 ? "OK:  " : "FAIL:", r0[0], r0[eyeW], kClear);
                        if (!ok2) ++g_failures;
                        ctx2->Unmap(rb2, 0);
                    }
                    rb2->Release();
                }
                opened->Release();
            }
            else
            {
                ++g_failures;
            }
            if (ctx2) ctx2->Release();
            if (dev2) dev2->Release();
        }
        shared->Release();
    }
    if (src) src->Release();
    ctx->Release();
    dev->Release();
    std::printf(g_failures == 0 ? "DEPTHSHARE PASS\n" : "DEPTHSHARE FAIL\n");
    return g_failures == 0 ? 0 : 1;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc > 1 && wcscmp(argv[1], L"--depthshare") == 0)
        return RunDepthShareTest();

    // Keep the smoke test's capture channel separate from a live game's
    // Local\VMT_GameCapture so it never clobbers a running session.
    if(!SetEnvironmentVariableW(L"VMT_TEST_DEMAND",L"1")) return 2;
    SetEnvironmentVariableW(L"VMT_GAME_CAPTURE_MMF", L"Local\\VMT_GameCapture_Smoke");
    const wchar_t* dll = argc > 1 ? argv[1] : L"GameCaptureHook.dll";
    HMODULE mod = LoadLibraryW(dll);
    if (!mod)
    {
        std::printf("FAIL: LoadLibraryW(%ls) err=%lu\n", dll, GetLastError());
        return 2;
    }
    // The hook initializes its dummy devices/hooks on a worker thread; wait
    // until it reports ready (typically ~1-2.5s).
    Sleep(2500);
    CaptureDemand lease;
    lease.init(1);
    if(!lease.words || lease.active()) return 2;
    lease.words[1]=DWORD(GetTickCount64())-2000;
    if(lease.active()) return 2;
    lease.words[1]=DWORD(GetTickCount64());
    if(!lease.active()) return 2;

    const UINT W = 1024, H = 1024;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1,
        D3D11_SDK_VERSION, &dev, nullptr, &ctx);
    Check(hr, "D3D11CreateDevice");
    if (FAILED(hr)) return 1;

    D3D11_TEXTURE2D_DESC cd{};
    cd.Width = W; cd.Height = H; cd.MipLevels = 1; cd.ArraySize = 1;
    cd.Format = DXGI_FORMAT_B8G8R8A8_UNORM; cd.SampleDesc.Count = 1;
    cd.Usage = D3D11_USAGE_DEFAULT; cd.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ID3D11Texture2D* color = nullptr;
    Check(dev->CreateTexture2D(&cd, nullptr, &color), "CreateTexture2D(color)");
    ID3D11RenderTargetView* rtv = nullptr;
    Check(dev->CreateRenderTargetView(color, nullptr, &rtv), "CreateRenderTargetView");

    D3D11_TEXTURE2D_DESC dd = cd;
    dd.Format = DXGI_FORMAT_R32_TYPELESS;
    dd.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
    ID3D11Texture2D* depth = nullptr;
    Check(dev->CreateTexture2D(&dd, nullptr, &depth), "CreateTexture2D(depth)");
    D3D11_DEPTH_STENCIL_VIEW_DESC dsvd{};
    dsvd.Format = DXGI_FORMAT_D32_FLOAT;
    dsvd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
    ID3D11DepthStencilView* dsv = nullptr;
    Check(dev->CreateDepthStencilView(depth, &dsvd, &dsv), "CreateDepthStencilView");

    ctx->ClearDepthStencilView(dsv, D3D11_CLEAR_DEPTH, 0.0f, 0);
    ctx->OMSetRenderTargets(1, &rtv, dsv);
    D3D11_VIEWPORT vp{}; vp.Width = (float)W; vp.Height = (float)H; vp.MaxDepth = 1.0f;
    ctx->RSSetViewports(1, &vp);
    const FLOAT black[4] = { 0, 0, 0, 0 };
    ctx->ClearRenderTargetView(rtv, black);

    // Copy from the large color+depth to another target (exercises CopyResource).
    ID3D11Texture2D* color2 = nullptr;
    Check(dev->CreateTexture2D(&cd, nullptr, &color2), "CreateTexture2D(color2)");
    ctx->CopyResource(color2, color);
    ctx->CopyResource(color2, color);
    ctx->OMSetRenderTargets(0, nullptr, nullptr);
    ctx->ClearState();
    ctx->Flush();

    // Deferred context: record the same transition sequence and execute it.
    ID3D11DeviceContext* def = nullptr;
    Check(dev->CreateDeferredContext(0, &def), "CreateDeferredContext");
    if (def)
    {
        ID3D11CommandList* cl = nullptr;
        def->ClearDepthStencilView(dsv, D3D11_CLEAR_DEPTH, 1.0f, 0);
        def->OMSetRenderTargets(1, &rtv, dsv);
        def->ClearRenderTargetView(rtv, black);
        def->OMSetRenderTargets(0, nullptr, nullptr);
        Check(def->FinishCommandList(FALSE, &cl), "FinishCommandList");
        if (cl)
        {
            ctx->ExecuteCommandList(cl, TRUE);
            cl->Release();
        }
        def->Release();
    }

    ctx->Flush();
    Sleep(150);

    // ---- capture engine end-to-end ----
    // Mirror the AC sequence: a double-wide D32 scene depth cleared once per
    // frame, two per-eye color targets, then each eye copied into a shared
    // submission texture. Verify the hook publishes shared capture handles and
    // that the shared color/depth contents are readable back.
    {
        const UINT EW = 512, EH = 512;
        D3D11_TEXTURE2D_DESC ed{};
        ed.Width = EW; ed.Height = EH; ed.MipLevels = 1; ed.ArraySize = 1;
        ed.Format = DXGI_FORMAT_R8G8B8A8_UNORM; ed.SampleDesc.Count = 1;
        ed.Usage = D3D11_USAGE_DEFAULT;
        ed.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        ID3D11Texture2D* eyeColor[2]{};
        ID3D11RenderTargetView* eyeRtv[2]{};
        for (int i = 0; i < 2; ++i)
        {
            Check(dev->CreateTexture2D(&ed, nullptr, &eyeColor[i]), i ? "capture: CreateTexture2D(eyeR)" : "capture: CreateTexture2D(eyeL)");
            if (eyeColor[i])
                Check(dev->CreateRenderTargetView(eyeColor[i], nullptr, &eyeRtv[i]), i ? "capture: RTV eyeR" : "capture: RTV eyeL");
        }

        D3D11_TEXTURE2D_DESC wd{};
        wd.Width = EW * 2; wd.Height = EH; wd.MipLevels = 1; wd.ArraySize = 1;
        wd.Format = DXGI_FORMAT_R32_TYPELESS; wd.SampleDesc.Count = 1;
        wd.Usage = D3D11_USAGE_DEFAULT;
        wd.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
        ID3D11Texture2D* wideDepth = nullptr;
        Check(dev->CreateTexture2D(&wd, nullptr, &wideDepth), "capture: CreateTexture2D(wideDepth)");
        D3D11_DEPTH_STENCIL_VIEW_DESC wdsvd{};
        wdsvd.Format = DXGI_FORMAT_D32_FLOAT;
        wdsvd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
        ID3D11DepthStencilView* wideDsv = nullptr;
        if (wideDepth)
            Check(dev->CreateDepthStencilView(wideDepth, &wdsvd, &wideDsv), "capture: DSV wideDepth");
        if (wideDsv)
            ctx->ClearDepthStencilView(wideDsv, D3D11_CLEAR_DEPTH, 0.4f, 0);
        if (eyeRtv[0] && wideDsv)
            ctx->OMSetRenderTargets(1, &eyeRtv[0], wideDsv);

        const FLOAT lcol[4] = { 0.25f, 0.5f, 0.75f, 1.0f };
        const FLOAT rcol[4] = { 0.125f, 0.375f, 0.625f, 1.0f };
        if (eyeRtv[0]) ctx->ClearRenderTargetView(eyeRtv[0], lcol);
        if (eyeRtv[1]) ctx->ClearRenderTargetView(eyeRtv[1], rcol);

        D3D11_TEXTURE2D_DESC sdesc = ed;
        sdesc.MiscFlags = D3D11_RESOURCE_MISC_SHARED;
        ID3D11Texture2D* submit[2]{};
        for (int i = 0; i < 2; ++i)
        {
            Check(dev->CreateTexture2D(&sdesc, nullptr, &submit[i]), i ? "capture: CreateTexture2D(submitR)" : "capture: CreateTexture2D(submitL)");
            if (submit[i] && eyeColor[i])
                ctx->CopySubresourceRegion(submit[i], 0, 0, 0, 0, eyeColor[i], 0, nullptr);
        }
        ctx->Flush();
        lease.words[1]=DWORD(GetTickCount64());
        Sleep(80);

        // The mirror app opens capture handles on its own device; use a second
        // device here to match (same-device reopen of a shared handle is not
        // supported by the runtime).
        ID3D11Device* appDev = nullptr;
        ID3D11DeviceContext* appCtx = nullptr;
        {
            D3D_FEATURE_LEVEL fl2 = D3D_FEATURE_LEVEL_11_0;
            Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl2, 1,
                D3D11_SDK_VERSION, &appDev, nullptr, &appCtx), "capture: CreateDevice(app)");
        }

        HANDLE mmf = OpenFileMappingW(FILE_MAP_READ, FALSE, L"Local\\VMT_GameCapture_Smoke");
        const bool gotMmf = mmf != nullptr;
        std::printf("%s: capture MMF opened\n", gotMmf ? "OK:  " : "FAIL:");
        if (!gotMmf) ++g_failures;
        if (mmf)
        {
            const auto* hdr = static_cast<const SharedGameHeader*>(MapViewOfFile(mmf, FILE_MAP_READ, 0, 0, sizeof(SharedGameHeader)));
            if (!hdr)
            {
                std::printf("FAIL: capture MapViewOfFile\n");
                ++g_failures;
            }
            else
            {
                const bool okHdr = hdr->magic == SharedGameHeader::kMagic && hdr->version == SharedGameHeader::kVersion &&
                    hdr->width == EW && hdr->height == EH && hdr->frameIndex >= 1 &&
                    hdr->depthDoubleWide == 1 && hdr->depthFormat == (uint32_t)DXGI_FORMAT_R32_FLOAT &&
                    hdr->leftColor[0] && hdr->rightColor[0] && hdr->leftDepth[0] &&
                    hdr->leftDepth[0] == hdr->rightDepth[0];
                std::printf("%s: capture header magic=%08X frame=%llu %ux%u depthDoubleWide=%u depthFmt=%u colorH=%llX/%llX depthH=%llX\n",
                    okHdr ? "OK:  " : "FAIL:", hdr->magic, (unsigned long long)hdr->frameIndex,
                    hdr->width, hdr->height, hdr->depthDoubleWide, hdr->depthFormat,
                    (unsigned long long)hdr->leftColor[0], (unsigned long long)hdr->rightColor[0],
                    (unsigned long long)hdr->leftDepth[0]);
                if (!okHdr) ++g_failures;

                // Read back the shared color handle for each eye.
                const float expect[2][4] = { {0.25f, 0.5f, 0.75f, 1.0f}, {0.125f, 0.375f, 0.625f, 1.0f} };
                D3D11_TEXTURE2D_DESC rd = ed;
                rd.Usage = D3D11_USAGE_STAGING;
                rd.BindFlags = 0;
                rd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                for (int i = 0; i < 2; ++i)
                {
                    const uint64_t handle = i == 0 ? hdr->leftColor[0] : hdr->rightColor[0];
                    ID3D11Texture2D* opened = nullptr;
                    ID3D11Texture2D* rb = nullptr;
                    bool ok = false;
                    HRESULT ohr = E_FAIL;
                    HRESULT rhr = E_FAIL;
                    if (appDev && handle && SUCCEEDED(ohr = appDev->OpenSharedResource(reinterpret_cast<HANDLE>(handle),
                            __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&opened))) &&
                        opened && SUCCEEDED(rhr = appDev->CreateTexture2D(&rd, nullptr, &rb)) && rb)
                    {
                        appCtx->CopyResource(rb, opened);
                        D3D11_MAPPED_SUBRESOURCE m{};
                        if (SUCCEEDED(appCtx->Map(rb, 0, D3D11_MAP_READ, 0, &m)))
                        {
                            const uint8_t* px = static_cast<const uint8_t*>(m.pData);
                            bool match = true;
                            for (int ch = 0; ch < 4; ++ch)
                            {
                                const int got = px[ch];
                                const int exp = static_cast<int>(expect[i][ch] * 255.0f + 0.5f);
                                if (std::abs(got - exp) > 2) match = false;
                            }
                            ok = match;
                            std::printf("%s: capture %s color rgba=%u,%u,%u,%u (expect %u,%u,%u,%u)\n",
                                ok ? "OK:  " : "FAIL:", i ? "right" : "left",
                                px[0], px[1], px[2], px[3],
                                static_cast<unsigned>(expect[i][0] * 255.0f + 0.5f),
                                static_cast<unsigned>(expect[i][1] * 255.0f + 0.5f),
                                static_cast<unsigned>(expect[i][2] * 255.0f + 0.5f),
                                static_cast<unsigned>(expect[i][3] * 255.0f + 0.5f));
                            appCtx->Unmap(rb, 0);
                        }
                        else { std::printf("FAIL: capture %s color map\n", i ? "right" : "left"); }
                    }
                    else
                    {
                        std::printf("FAIL: capture %s color open hr=0x%08X create hr=0x%08X\n",
                            i ? "right" : "left", static_cast<unsigned>(ohr), static_cast<unsigned>(rhr));
                    }
                    if (!ok) ++g_failures;
                    if (rb) rb->Release();
                    if (opened) opened->Release();
                }

                // Read back the shared double-wide depth texture.
                {
                    ID3D11Texture2D* opened = nullptr;
                    D3D11_TEXTURE2D_DESC drd{};
                    drd.Width = EW * 2; drd.Height = EH; drd.MipLevels = 1; drd.ArraySize = 1;
                    drd.Format = DXGI_FORMAT_R32_FLOAT; drd.SampleDesc.Count = 1;
                    drd.Usage = D3D11_USAGE_STAGING; drd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                    ID3D11Texture2D* rb = nullptr;
                    bool ok = false;
                    HRESULT ohr = E_FAIL;
                    HRESULT rhr = E_FAIL;
                    if (appDev && hdr->leftDepth[0] && SUCCEEDED(ohr = appDev->OpenSharedResource(
                            reinterpret_cast<HANDLE>(hdr->leftDepth[0]),
                            __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&opened))) &&
                        opened && SUCCEEDED(rhr = appDev->CreateTexture2D(&drd, nullptr, &rb)) && rb)
                    {
                        appCtx->CopyResource(rb, opened);
                        D3D11_MAPPED_SUBRESOURCE m{};
                        if (SUCCEEDED(appCtx->Map(rb, 0, D3D11_MAP_READ, 0, &m)))
                        {
                            const float* row = static_cast<const float*>(m.pData);
                            const float left = row[0];
                            const float right = row[EW];
                            ok = std::abs(left - 0.4f) < 1e-5f && std::abs(right - 0.4f) < 1e-5f;
                            std::printf("%s: capture wide depth left=%g right=%g (expect 0.4)\n",
                                ok ? "OK:  " : "FAIL:", left, right);
                            appCtx->Unmap(rb, 0);
                        }
                        else { std::printf("FAIL: capture depth map\n"); }
                    }
                    else
                    {
                        std::printf("FAIL: capture depth open hr=0x%08X create hr=0x%08X\n",
                            static_cast<unsigned>(ohr), static_cast<unsigned>(rhr));
                    }
                    if (!ok) ++g_failures;
                    if (rb) rb->Release();
                    if (opened) opened->Release();
                }

                // Projection recovery: upload a synthetic perspective matrix
                // through a dynamic constant buffer and verify the hook derives
                // near/far from Map/Unmap and publishes them.
                {
                    D3D11_BUFFER_DESC cbd{};
                    cbd.ByteWidth = 256; cbd.Usage = D3D11_USAGE_DYNAMIC;
                    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
                    cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
                    ID3D11Buffer* cb = nullptr;
                    Check(dev->CreateBuffer(&cbd, nullptr, &cb), "projection: CreateBuffer(dynamic cb)");
                    if (cb)
                    {
                        const float nearZ = 0.05f, farZ = 300.0f;
                        const float a = farZ / (nearZ - farZ);
                        const float b = nearZ * farZ / (nearZ - farZ);
                        D3D11_MAPPED_SUBRESOURCE m{};
                        if (SUCCEEDED(ctx->Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)) && m.pData)
                        {
                            float* mm = static_cast<float*>(m.pData);
                            ZeroMemory(mm, cbd.ByteWidth);
                            mm[0] = 1.1f; mm[5] = 0.9f;
                            mm[8] = 0.125f; mm[9] = -0.0625f; // off-centre stereo terms
                            mm[10] = a; mm[11] = -1.0f; mm[14] = b;
                            ctx->Unmap(cb, 0);
                        }
                        ctx->CopySubresourceRegion(submit[0], 0, 0, 0, 0, eyeColor[0], 0, nullptr);
                        ctx->CopySubresourceRegion(submit[1], 0, 0, 0, 0, eyeColor[1], 0, nullptr);
                        ctx->Flush();
                        Sleep(100);
                        const bool ok = std::fabs(hdr->nearZ - nearZ) < 1e-4f &&
                            std::fabs(hdr->farZ - farZ) < 0.5f && hdr->depthReversedZ == 0;
                        std::printf("%s: projection recovered near=%.4f far=%.2f rev=%u (expect %.4f %.2f 0)\n",
                            ok ? "OK:  " : "FAIL:", hdr->nearZ, hdr->farZ, hdr->depthReversedZ, nearZ, farZ);
                        if (!ok) ++g_failures;
                        cb->Release();
                    }
                }

                // Reversed-Z projection via UpdateSubresource (default buffer).
                {
                    Sleep(300);
                    D3D11_BUFFER_DESC cbd{};
                    cbd.ByteWidth = 128; cbd.Usage = D3D11_USAGE_DEFAULT;
                    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
                    ID3D11Buffer* cb = nullptr;
                    Check(dev->CreateBuffer(&cbd, nullptr, &cb), "projection: CreateBuffer(default cb)");
                    if (cb)
                    {
                        const float nearZ = 0.03f, farZ = 500.0f;
                        float data[32]{};
                        // Reversed-Z RH: a = n/(f-n), b = n*f/(f-n), wz = -1.
                        const float a = nearZ / (farZ - nearZ);
                        const float b = nearZ * farZ / (farZ - nearZ);
                        data[4 + 0] = 1.0f; data[4 + 5] = 1.0f;
                        data[4 + 8] = 0.2f; data[4 + 9] = 0.1f;
                        data[4 + 10] = a; data[4 + 11] = -1.0f; data[4 + 14] = b;
                        ctx->UpdateSubresource(cb, 0, nullptr, data, 0, 0);
                        ctx->CopySubresourceRegion(submit[0], 0, 0, 0, 0, eyeColor[0], 0, nullptr);
                        ctx->CopySubresourceRegion(submit[1], 0, 0, 0, 0, eyeColor[1], 0, nullptr);
                        ctx->Flush();
                        Sleep(100);
                        const bool ok = std::fabs(hdr->nearZ - nearZ) < 1e-4f &&
                            std::fabs(hdr->farZ - farZ) < 1e-2f && hdr->depthReversedZ == 1;
                        std::printf("%s: projection reversed near=%.4f far=%.2f rev=%u (expect %.4f %.2f 1)\n",
                            ok ? "OK:  " : "FAIL:", hdr->nearZ, hdr->farZ, hdr->depthReversedZ, nearZ, farZ);
                        if (!ok) ++g_failures;
                        cb->Release();
                    }
                }

                UnmapViewOfFile(hdr);
            }
            CloseHandle(mmf);
        }

        ctx->OMSetRenderTargets(0, nullptr, nullptr);
        if (appCtx) appCtx->Release();
        if (appDev) appDev->Release();
        for (int i = 0; i < 2; ++i)
        {
            if (submit[i]) submit[i]->Release();
            if (eyeRtv[i]) eyeRtv[i]->Release();
            if (eyeColor[i]) eyeColor[i]->Release();
        }
        if (wideDsv) wideDsv->Release();
        if (wideDepth) wideDepth->Release();
    }

    if (rtv) rtv->Release();
    if (dsv) dsv->Release();
    if (color) color->Release();
    if (color2) color2->Release();
    if (depth) depth->Release();
    ctx->Release();
    dev->Release();
    // Deliberately do not FreeLibrary the hook DLL (it stays loaded until process exit).
    std::printf(g_failures == 0 ? "SMOKE PASS\n" : "SMOKE FAIL\n");
    return g_failures == 0 ? 0 : 1;
}
