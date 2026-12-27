#include "VmtUnrealPublisher.h"
#include <MinHook.h>
#include <atomic>
#include <memory>

namespace {
using Microsoft::WRL::ComPtr;
using Create=HRESULT(STDMETHODCALLTYPE*)(ID3D11Device*,ID3D11Resource*,const D3D11_RENDER_TARGET_VIEW_DESC*,ID3D11RenderTargetView**);
using Bind=void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView*const*,ID3D11DepthStencilView*);
Create createView;
Bind bind;
SRWLOCK gate=SRWLOCK_INIT;
std::atomic<bool> enabled{false};
struct Stream {
    VmtUnrealPublisher pub{GetCurrentProcessId()};
    ComPtr<ID3D11Texture2D> image;
    ComPtr<ID3D11RenderTargetView> view;
};
std::unique_ptr<Stream> stream;
std::atomic<ID3D11RenderTargetView*> selected{};
std::atomic<ID3D11DeviceContext*> bound{};

HRESULT STDMETHODCALLTYPE onCreate(ID3D11Device* device,ID3D11Resource* res,const D3D11_RENDER_TARGET_VIEW_DESC* desc,ID3D11RenderTargetView** out){
    HRESULT result=createView(device,res,desc,out);
    if(enabled && SUCCEEDED(result) && out && *out && res && !selected){
        ComPtr<ID3D11Texture2D> tex;
        if(SUCCEEDED(res->QueryInterface(IID_PPV_ARGS(&tex)))){
            D3D11_TEXTURE2D_DESC d{};
            tex->GetDesc(&d);
            if(d.ArraySize==1 && d.SampleDesc.Count==1 && d.MipLevels==1 &&
               (d.Format==DXGI_FORMAT_B8G8R8A8_UNORM || d.Format==DXGI_FORMAT_B8G8R8A8_TYPELESS)){
                AcquireSRWLockExclusive(&gate);
                if(stream && !selected && stream->pub.Requested() && stream->pub.Matches(d.Width,d.Height)){
                    stream->image=tex;
                    stream->view=*out;
                    selected=*out;
                }
                ReleaseSRWLockExclusive(&gate);
            }
        }
    }
    return result;
}

void STDMETHODCALLTYPE onBind(ID3D11DeviceContext* ctx,UINT n,ID3D11RenderTargetView*const* views,ID3D11DepthStencilView* depth){
    bind(ctx,n,views,depth);
    auto view=selected.load(std::memory_order_relaxed);
    if(!view)return;
    if(n && views && views[0]==view){
        if(ctx->GetType()==D3D11_DEVICE_CONTEXT_IMMEDIATE)bound=ctx;
    }else if(bound.load(std::memory_order_relaxed)==ctx){
        bound=nullptr;
        if(!TryAcquireSRWLockExclusive(&gate))return;
        if(stream && stream->view.Get()==view)stream->pub.Publish(stream->image.Get());
        ReleaseSRWLockExclusive(&gate);
    }
}

bool install(){
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,
            D3D11_SDK_VERSION,&dev,nullptr,&ctx)))return false;
    auto create=(*reinterpret_cast<void***>(dev.Get()))[9];
    auto set=(*reinterpret_cast<void***>(ctx.Get()))[33];
    HMODULE self;
    if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&onBind),&self))return false;
    return MH_Initialize()==MH_OK &&
           MH_CreateHook(create,reinterpret_cast<void*>(&onCreate),reinterpret_cast<void**>(&createView))==MH_OK &&
           MH_CreateHook(set,reinterpret_cast<void*>(&onBind),reinterpret_cast<void**>(&bind))==MH_OK &&
           MH_EnableHook(MH_ALL_HOOKS)==MH_OK;
}
}

// Lua passes true as the only argument. Return that stack value only when
// the desktop signals this process. No rendering or hooks during discovery.
extern "C" __declspec(dllexport) int vmt_listen(void*){
    static HANDLE request=[](){
        wchar_t name[96];
        swprintf_s(name,L"Local\\VMT_UnrealConnect_v3_%lu",GetCurrentProcessId());
        return CreateEventW(nullptr,FALSE,FALSE,name);
    }();
    return request && WaitForSingleObject(request,0)==WAIT_OBJECT_0 ? 1 : 0;
}

extern "C" __declspec(dllexport) int vmt_begin(void*){
    auto candidate=std::make_unique<Stream>();
    if(!candidate->pub.Requested())return 0;
    static const bool installed=install();
    if(!installed)return 0;
    AcquireSRWLockExclusive(&gate);
    stream=std::move(candidate);
    enabled=true;
    ReleaseSRWLockExclusive(&gate);
    return 0;
}
extern "C" __declspec(dllexport) int vmt_end(void*){
    enabled=false;
    AcquireSRWLockExclusive(&gate);
    selected=nullptr;bound=nullptr;stream.reset();
    ReleaseSRWLockExclusive(&gate);
    return 0;
}
