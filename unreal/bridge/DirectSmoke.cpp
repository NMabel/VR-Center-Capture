#include "VmtUnrealPublisher.h"
#include <cstdio>
using Microsoft::WRL::ComPtr;
int main(){
    wchar_t name[96];
    swprintf_s(name,L"Local\\VMT_UnrealLive_v3_%lu",GetCurrentProcessId());
    auto map=CreateFileMappingW(INVALID_HANDLE_VALUE,nullptr,PAGE_READWRITE,0,40,name);
    auto h=static_cast<volatile ULONGLONG*>(MapViewOfFile(map,FILE_MAP_ALL_ACCESS,0,0,40));
    if(!h)return 1;
    h[4]=(540ull<<32)|1280;h[0]=0x31554D56;h[3]=GetTickCount64();
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,
                          D3D11_SDK_VERSION,&dev,nullptr,&ctx)))return 2;
    auto dll=LoadLibraryW(L"VmtUnrealBridge.dll");
    using Entry=int(*)(void*);
    auto start=(Entry)GetProcAddress(dll,"vmt_begin"),stop=(Entry)GetProcAddress(dll,"vmt_end");
    if(!start||!stop)return 3;
    start(nullptr);
    auto make=[&](UINT w,UINT y){
        D3D11_TEXTURE2D_DESC d{w,y,1,1,DXGI_FORMAT_B8G8R8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_RENDER_TARGET,0,0};
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<ID3D11RenderTargetView> r;
        if(SUCCEEDED(dev->CreateTexture2D(&d,nullptr,&tex)))dev->CreateRenderTargetView(tex.Get(),nullptr,&r);
        return r;
    };
    auto image=make(1280,540),marker=make(2,2);
    if(!image||!marker)return 4;
    float a[]={.3125f,.6875f,.15625f,1},b[]={.3125f,.6875f,.84375f,1},color[]={.75f,.25f,.5f,1};
    ctx->ClearRenderTargetView(marker.Get(),b);
    if(h[1])return 5;
    ctx->ClearRenderTargetView(image.Get(),a);
    for(int i=0;i<30;i++){
        h[3]=GetTickCount64();
        ctx->OMSetRenderTargets(1,image.GetAddressOf(),nullptr);
        ctx->ClearRenderTargetView(image.Get(),color);
        ctx->OMSetRenderTargets(0,nullptr,nullptr);
        ctx->ClearRenderTargetView(marker.Get(),b);
        ctx->Flush();
        Sleep(34);
    }
    const auto count=h[0]>>33;
    h[3]=0;
    ctx->ClearRenderTargetView(marker.Get(),b);
    stop(nullptr);
    printf("Published %llu/30, final %llu\n",count,h[0]>>33);
    return count>0 && count==(h[0]>>33)?0:6;
}
