#pragma once
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <cstdint>
#include <cwchar>

// Called on the thread owning the D3D11 immediate context, after rendering.
// Source contract: display-encoded 640x360 BGRA8. One publisher per session.
class VmtUnrealPublisher {
    struct Header {
        LONG magic, sequence;
        ULONGLONG handle, produced, requested;
    };
    static_assert(sizeof(Header)==32,"Unreal bridge layout");
    HANDLE mapping=nullptr;
    Header* header=nullptr;
    Microsoft::WRL::ComPtr<ID3D11Texture2D> texture;
    Microsoft::WRL::ComPtr<IDXGIKeyedMutex> mutex;
    HANDLE handle=nullptr;
    bool live=false;
    wchar_t name[96]=L"Local\\VMT_UnrealSnapshot_v1";
public:
    explicit VmtUnrealPublisher(DWORD pid=0){
        live=pid!=0;
        if(live) swprintf_s(name,L"Local\\VMT_UnrealLive_v3_%lu",pid);
    }
    VmtUnrealPublisher(const VmtUnrealPublisher&)=delete;
    VmtUnrealPublisher& operator=(const VmtUnrealPublisher&)=delete;
    ~VmtUnrealPublisher(){
        if(header) UnmapViewOfFile(header);
        if(mapping) CloseHandle(mapping);
    }
    bool Requested(){
        if(!header){
            mapping=OpenFileMappingW(FILE_MAP_ALL_ACCESS,FALSE,name);
            if(!mapping)return false;
            header=static_cast<Header*>(MapViewOfFile(mapping,FILE_MAP_ALL_ACCESS,0,0,sizeof(Header)+(live?8:0)));
            if(!header){CloseHandle(mapping);mapping=nullptr;return false;}
        }
        return header->magic==0x31554D56 && header->requested && GetTickCount64()-header->requested<1500;
    }
    bool Matches(UINT w,UINT h) const {
        if(!live)return w==640 && h==360;
        if(!header)return false;
        auto size=reinterpret_cast<const UINT*>(header+1);
        return w==size[0] && h==size[1] && w>0 && h>0 && w<=8192 && h<=8192 && w*h<=16777216;
    }
    bool Publish(ID3D11Texture2D* image){
        if(!image||!Requested())return false;
        D3D11_TEXTURE2D_DESC d{};
        image->GetDesc(&d);
        if(!Matches(d.Width,d.Height)||d.MipLevels!=1||d.ArraySize!=1||d.SampleDesc.Count!=1||
           (d.Format!=DXGI_FORMAT_B8G8R8A8_UNORM&&d.Format!=DXGI_FORMAT_B8G8R8A8_TYPELESS)) return false;
        Microsoft::WRL::ComPtr<ID3D11Device> device;
        image->GetDevice(&device);
        if(!texture){
            d.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
            d.Usage=D3D11_USAGE_DEFAULT;
            d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET;
            d.CPUAccessFlags=0;
            d.MiscFlags=D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
            Microsoft::WRL::ComPtr<ID3D11Texture2D> candidate;
            Microsoft::WRL::ComPtr<IDXGIResource> res;
            if(FAILED(device->CreateTexture2D(&d,nullptr,&candidate))||FAILED(candidate.As(&res))||
               FAILED(res->GetSharedHandle(&handle))||FAILED(candidate.As(&mutex)))return false;
            texture=candidate;
        }
        Microsoft::WRL::ComPtr<ID3D11Device> owner;
        texture->GetDevice(&owner);
        if(owner.Get()!=device.Get()||mutex->AcquireSync(0,0)!=S_OK)return false;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> ctx;
        device->GetImmediateContext(&ctx);
        InterlockedExchange(&header->sequence,header->sequence|1);
        ctx->CopyResource(texture.Get(),image);
        header->produced=GetTickCount64();
        header->handle=reinterpret_cast<uintptr_t>(handle);
        if(FAILED(mutex->ReleaseSync(0)))return false;
        InterlockedIncrement(&header->sequence);
        return true;
    }
};
