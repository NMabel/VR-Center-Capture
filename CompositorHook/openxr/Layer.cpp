#include "Bridge.h"
#include "Pack.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace {
struct Dispatch {
    PFN_xrGetInstanceProcAddr gipa{};
    PFN_xrDestroyInstance destroy{};
    PFN_xrCreateSession createSession{};
    PFN_xrDestroySession destroySession{};
    PFN_xrCreateSwapchain createChain{};
    PFN_xrDestroySwapchain destroyChain{};
    PFN_xrEnumerateSwapchainImages enumerate{};
    PFN_xrAcquireSwapchainImage acquire{};
    PFN_xrWaitSwapchainImage wait{};
    PFN_xrReleaseSwapchainImage release{};
    PFN_xrEndFrame end{};
};
struct Format {
    DXGI_FORMAT texture{}, view{};
    bool depth{};
};
Format supported(DXGI_FORMAT f) {
    switch (f) {
    case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
    case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_R10G10B10A2_UNORM: case DXGI_FORMAT_R16G16B16A16_FLOAT: return {f,f,false};
    case DXGI_FORMAT_D16_UNORM: return {DXGI_FORMAT_R16_TYPELESS,DXGI_FORMAT_R16_UNORM,true};
    case DXGI_FORMAT_D32_FLOAT: return {DXGI_FORMAT_R32_TYPELESS,DXGI_FORMAT_R32_FLOAT,true};
    case DXGI_FORMAT_D24_UNORM_S8_UINT: return {DXGI_FORMAT_R24G8_TYPELESS,DXGI_FORMAT_R24_UNORM_X8_TYPELESS,true};
    case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: return {DXGI_FORMAT_R32G8X24_TYPELESS,DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS,true};
    default: return {};
    }
}

struct Chain {
    Format fmt;
    uint32_t format{};
    uint32_t w{},h{},slices{},samples{};
    std::vector<XrSwapchainImageD3D11KHR> images; // borrowed, lifetime ends at destroy
    std::deque<uint32_t> acquired;
    bool waited{}, valid{};
    ComPtr<ID3D11Texture2D> copy;
    ComPtr<ID3D11ShaderResourceView> views[2];

    void clear() { valid=false; copy.Reset(); for (auto& v:views) v.Reset(); }

    bool snapshot(ID3D11Device* device, ID3D11DeviceContext* ctx, uint32_t index) {
        if (index >= images.size()) return false;
        auto src = images[index].texture;
        if (!src) return false;
        D3D11_TEXTURE2D_DESC d{};
        src->GetDesc(&d);
        if (d.Width!=w || d.Height!=h || d.ArraySize!=slices || d.MipLevels!=1 ||
            d.SampleDesc.Count!=samples || (d.MiscFlags & (D3D11_RESOURCE_MISC_RESTRICTED_CONTENT |
            D3D11_RESOURCE_MISC_HW_PROTECTED))) return false;
        bool resolve = samples>1 && !fmt.depth;
        if (!copy) {
            d.Format=fmt.texture;
            d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            d.MiscFlags=d.CPUAccessFlags=0;
            d.Usage=D3D11_USAGE_DEFAULT;
            if (resolve) d.SampleDesc={1,0};
            if (FAILED(device->CreateTexture2D(&d,nullptr,&copy))) return false;
            for (UINT i=0;i<slices;++i) {
                D3D11_SHADER_RESOURCE_VIEW_DESC v{};
                v.Format=fmt.view;
                if (d.SampleDesc.Count>1) {
                    v.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DMSARRAY;
                    v.Texture2DMSArray={i,1};
                } else {
                    v.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
                    v.Texture2DArray={0,1,i,1};
                }
                if (FAILED(device->CreateShaderResourceView(copy.Get(),&v,&views[i]))) {clear(); return false;}
            }
        }
        if (resolve) {
            for (UINT i=0;i<slices;++i) ctx->ResolveSubresource(copy.Get(),i,src,i,fmt.view);
        } else ctx->CopyResource(copy.Get(),src);
        return true;
    }
};

template<class T> const T* find(const void* p, XrStructureType type) {
    for (auto b=static_cast<const XrBaseInStructure*>(p);b;b=b->next)
        if (b->type==type) return reinterpret_cast<const T*>(b);
    return nullptr;
}
struct Constants {
    XrRect2Di rect, depthRect;
    UINT width,height,eye,samples;
    float minDepth,maxDepth,nearInv,farInv;
};
static_assert(sizeof(Constants)==64);
struct Session {
    std::mutex guard;
    XrSession handle{};
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx,deferred;
    ComPtr<ID3D11ComputeShader> pack;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11Texture2D> atlas;
    ComPtr<ID3D11UnorderedAccessView> uav;
    ComPtr<IDXGIKeyedMutex> key;
    Mapping mapping;
    uint64_t probe{}, generation{};
    Frame meta{};
    std::unordered_map<XrSwapchain,Chain> chains;

    bool active() {
        auto now=GetTickCount64();
        if (!mapping.data) {
            if (probe>now) return false;
            probe=now+250;
            if (!mapping.open()) return false;
        }
        auto t=static_cast<DWORD>(mapping.data->requestMs);
        if (!t || DWORD(now)-t>1500) {
            mapping.close();
            for (auto& c:chains) c.second.clear();
            uav.Reset(); key.Reset(); atlas.Reset();
            return false;
        }
        return true;
    }

    bool prepare(UINT w,UINT h) {
        if (key && meta.width==w && meta.height==h) return true;
        if (!pack && FAILED(device->CreateComputeShader(g_pack,sizeof(g_pack),nullptr,&pack))) return false;
        if (!deferred && FAILED(device->CreateDeferredContext(0,&deferred))) return false;
        D3D11_BUFFER_DESC b{};
        b.ByteWidth=sizeof(Constants); b.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        if (!constants && FAILED(device->CreateBuffer(&b,nullptr,&constants))) return false;
        D3D11_TEXTURE2D_DESC d{};
        d.Width=2*w; d.Height=h; d.ArraySize=d.MipLevels=d.SampleDesc.Count=1;
        d.Format=DXGI_FORMAT_R16G16B16A16_FLOAT;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS;
        d.MiscFlags=D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<IDXGIResource> resource;
        ComPtr<IDXGIKeyedMutex> mutex;
        ComPtr<ID3D11UnorderedAccessView> result;
        HANDLE shared{};
        if (FAILED(device->CreateTexture2D(&d,nullptr,&tex)) ||
            FAILED(device->CreateUnorderedAccessView(tex.Get(),nullptr,&result)) ||
            FAILED(tex.As(&mutex)) || FAILED(tex.As(&resource)) ||
            FAILED(resource->GetSharedHandle(&shared))) return false;
        atlas=tex; uav=result; key=mutex;
        meta.width=w; meta.height=h; meta.handle=reinterpret_cast<uintptr_t>(shared);
        meta.generation=++generation;
        return true;
    }

    Chain* lookup(const XrSwapchainSubImage& image,bool depth) {
        auto it=chains.find(image.swapchain);
        if (it==chains.end()) return nullptr;
        auto& c=it->second;
        auto& r=image.imageRect;
        if (!c.valid || c.fmt.depth!=depth || image.imageArrayIndex>=c.slices ||
            r.offset.x<0 || r.offset.y<0 || r.extent.width<=0 || r.extent.height<=0 ||
            UINT(r.offset.x)+UINT(r.extent.width)>c.w || UINT(r.offset.y)+UINT(r.extent.height)>c.h) return nullptr;
        return &c;
    }
    bool publish(const XrCompositionLayerProjection& layer, XrTime time) {
        if (layer.viewCount!=2 || !layer.views) return false;
        auto& size=layer.views[0].subImage.imageRect.extent;
        Constants data[2]{};
        ID3D11ShaderResourceView* inputs[2][3]{};
        for (UINT i=0;i<2;i++) {
            const auto& eye=layer.views[i];
            auto color=lookup(eye.subImage,false);
            if (!color) return false;
            inputs[i][0]=color->views[eye.subImage.imageArrayIndex].Get();
            meta.eyes[i]={eye.pose,eye.fov};
            auto& cb=data[i];
            cb.width=size.width; cb.height=size.height; cb.eye=i;
            cb.rect=eye.subImage.imageRect;
            auto& info=meta.info[i];
            info={UINT(cb.rect.extent.width),UINT(cb.rect.extent.height),color->format,color->samples};
            auto z=find<XrCompositionLayerDepthInfoKHR>(eye.next,XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR);
            if (!z || !(z->minDepth>=0 && z->minDepth<z->maxDepth && z->maxDepth<=1 &&
                z->nearZ>0 && z->farZ>0 && z->nearZ!=z->farZ)) continue;
            auto depth=lookup(z->subImage,true);
            if (!depth) continue;
            cb.depthRect=z->subImage.imageRect; cb.samples=depth->samples;
            info.depthFormat=depth->format; info.depthSamples=depth->samples;
            info.depthWidth=cb.depthRect.extent.width; info.depthHeight=cb.depthRect.extent.height;
            info.nearZ=z->nearZ; info.farZ=z->farZ;
            inputs[i][cb.samples>1?2:1]=depth->views[z->subImage.imageArrayIndex].Get();
            cb.minDepth=z->minDepth; cb.maxDepth=z->maxDepth;
            cb.nearInv=1.f/z->nearZ; cb.farInv=1.f/z->farZ;
        }
        if (!prepare(size.width,size.height)) return false;
        meta.depth=data[0].samples && data[1].samples;
        // A deferred list with restoration keeps the game's bindings intact.
        deferred->CSSetShader(pack.Get(),nullptr,0);
        deferred->CSSetConstantBuffers(0,1,constants.GetAddressOf());
        deferred->CSSetUnorderedAccessViews(0,1,uav.GetAddressOf(),nullptr);
        for (UINT i=0;i<2;i++) {
            deferred->UpdateSubresource(constants.Get(),0,nullptr,&data[i],0,0);
            deferred->CSSetShaderResources(0,3,inputs[i]);
            deferred->Dispatch((size.width+7)/8,(size.height+7)/8,1);
        }
        ComPtr<ID3D11CommandList> list;
        if (FAILED(deferred->FinishCommandList(FALSE,&list))) return false;
        auto* channel=mapping.data;
        if (key->AcquireSync(0,0)!=S_OK) return true; // never wait for a spectator
        auto seq=channel->sequence;
        if (!(seq&1) && InterlockedCompareExchange(&channel->sequence,seq+1,seq)==seq) {
            ctx->ExecuteCommandList(list.Get(),TRUE);
            ctx->Flush();
            meta.ticks=GetTickCount64(); meta.displayTime=time;
            channel->frame=meta;
            InterlockedIncrement(&channel->sequence);
        }
        key->ReleaseSync(0);
        return true;
    }
};
// Capture the primary session only. No runtime calls are made under our locks.
std::mutex registry;
Dispatch next{};
XrInstance primary{};
std::shared_ptr<Session> current;
std::shared_ptr<Session> session() {
    std::lock_guard<std::mutex> lock(registry);
    return current;
}
void detach(XrSession h=nullptr) {
    std::shared_ptr<Session> old;
    {
        std::lock_guard<std::mutex> lock(registry);
        if (current && (!h || current->handle==h)) old.swap(current);
    }
}
XrResult XRAPI_CALL destroyInstance(XrInstance h) {
    detach();
    auto r=next.destroy(h);
    if (XR_SUCCEEDED(r)) primary=nullptr;
    return r;
}
XrResult XRAPI_CALL createSession(XrInstance instance,const XrSessionCreateInfo* info,XrSession* out) {
    auto r=next.createSession(instance,info,out);
    if (XR_FAILED(r) || instance!=primary || session()) return r;
    try {
        auto binding=find<XrGraphicsBindingD3D11KHR>(info->next,XR_TYPE_GRAPHICS_BINDING_D3D11_KHR);
        if (!binding || !binding->device || binding->device->GetFeatureLevel()<D3D_FEATURE_LEVEL_11_0) return r;
        auto s=std::make_shared<Session>();
        PFN_xrGetInstanceProperties properties{};
        XrInstanceProperties props{XR_TYPE_INSTANCE_PROPERTIES};
        if (XR_SUCCEEDED(next.gipa(instance,"xrGetInstanceProperties",reinterpret_cast<PFN_xrVoidFunction*>(&properties))) &&
            properties && XR_SUCCEEDED(properties(instance,&props)))
            memcpy(s->meta.runtime,props.runtimeName,sizeof(props.runtimeName));
        s->handle=*out; s->device=binding->device; s->device->GetImmediateContext(&s->ctx);
        ComPtr<IDXGIDevice> dx; ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        if (FAILED(s->device.As(&dx)) || FAILED(dx->GetAdapter(&adapter)) || FAILED(adapter->GetDesc(&desc))) return r;
        s->meta.adapter=desc.AdapterLuid; s->meta.magic=Magic; s->meta.pid=GetCurrentProcessId();
        LARGE_INTEGER stamp{}; QueryPerformanceCounter(&stamp); s->generation=stamp.QuadPart;
        std::lock_guard<std::mutex> lock(registry);
        if (!current) current=s;
    } catch (...) {}
    return r;
}
XrResult XRAPI_CALL destroySession(XrSession h) {
    detach(h);
    return next.destroySession(h);
}
XrResult XRAPI_CALL createChain(XrSession h,const XrSwapchainCreateInfo* info,XrSwapchain* out) {
    auto s=session();
    if (!s || h!=s->handle || !info || info->faceCount!=1 || info->mipCount!=1 || info->arraySize>2 ||
        (info->createFlags & XR_SWAPCHAIN_CREATE_PROTECTED_CONTENT_BIT) || info->width>8192 || info->height>8192)
        return next.createChain(h,info,out);
    auto fmt=supported(static_cast<DXGI_FORMAT>(info->format));
    if (!fmt.texture || !(info->usageFlags & (fmt.depth?XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT:XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT)))
        return next.createChain(h,info,out);
    auto ci=*info;
    ci.usageFlags|=XR_SWAPCHAIN_USAGE_TRANSFER_SRC_BIT;
    auto r=next.createChain(h,&ci,out);
    if (XR_FAILED(r)) return ci.usageFlags!=info->usageFlags ? next.createChain(h,info,out) : r;
    try {
        UINT n=0;
        if (XR_FAILED(next.enumerate(*out,0,&n,nullptr)) || !n || n>128) return r;
        Chain c;
        c.images.resize(n,{XR_TYPE_SWAPCHAIN_IMAGE_D3D11_KHR});
        if (XR_FAILED(next.enumerate(*out,n,&n,reinterpret_cast<XrSwapchainImageBaseHeader*>(c.images.data())))) return r;
        c.w=ci.width; c.h=ci.height; c.slices=ci.arraySize; c.samples=ci.sampleCount; c.fmt=fmt; c.format=static_cast<uint32_t>(ci.format);
        std::lock_guard<std::mutex> l(s->guard);
        s->chains.emplace(*out,std::move(c));
    } catch (...) {}
    return r;
}
XrResult XRAPI_CALL destroyChain(XrSwapchain h) {
    if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        s->chains.erase(h);
    }
    return next.destroyChain(h);
}
XrResult XRAPI_CALL acquire(XrSwapchain h,const XrSwapchainImageAcquireInfo* info,uint32_t* index) {
    auto r=next.acquire(h,info,index);
    if (XR_SUCCEEDED(r)) if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            try { it->second.acquired.push_back(*index); }
            catch (...) { s->chains.erase(it); }
        }
    }
    return r;
}
XrResult XRAPI_CALL waitImage(XrSwapchain h,const XrSwapchainImageWaitInfo* info) {
    auto r=next.wait(h,info);
    if (r==XR_SUCCESS || r==XR_SESSION_LOSS_PENDING) if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) it->second.waited=true;
    }
    return r;
}
XrResult XRAPI_CALL release(XrSwapchain h,const XrSwapchainImageReleaseInfo* info) {
    auto s=session();
    bool copied=false;
    if (s) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            auto& c=it->second;
            // The runtime owns the image after release. Only read our private copy at endFrame.
            if (c.waited && !c.acquired.empty() && s->active())
                copied=c.snapshot(s->device.Get(),s->ctx.Get(),c.acquired.front());
        }
    }
    auto r=next.release(h,info);
    if (s) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            auto& c=it->second;
            c.valid=copied && XR_SUCCEEDED(r);
            if (XR_SUCCEEDED(r)) {
                c.waited=false;
                if (!c.acquired.empty()) c.acquired.pop_front();
            }
        }
    }
    return r;
}
XrResult XRAPI_CALL endFrame(XrSession h,const XrFrameEndInfo* info) {
    auto s=session();
    if (s && h==s->handle && info && info->layers) {
        std::lock_guard<std::mutex> l(s->guard);
        if (s->active()) for (UINT i=0;i<info->layerCount;i++) {
            auto p=info->layers[i];
            if (p && p->type==XR_TYPE_COMPOSITION_LAYER_PROJECTION &&
                s->publish(*reinterpret_cast<const XrCompositionLayerProjection*>(p),info->displayTime)) break;
        }
    }
    return next.end(h,info);
}
XrResult XRAPI_CALL getProc(XrInstance h,const char* name,PFN_xrVoidFunction* out) {
    if (!name || !out) return XR_ERROR_VALIDATION_FAILURE;
    if (!strcmp(name,"xrGetInstanceProcAddr")) {
        *out=reinterpret_cast<PFN_xrVoidFunction>(getProc); return XR_SUCCESS;
    }
    if (!next.gipa) return XR_ERROR_FUNCTION_UNSUPPORTED;
    auto r=next.gipa(h,name,out);
    if (XR_FAILED(r) || !*out || !primary || h!=primary) return r;
#define INTERCEPT(fn,impl) if (!strcmp(name,#fn)) *out=reinterpret_cast<PFN_xrVoidFunction>(static_cast<PFN_##fn>(impl))
    INTERCEPT(xrDestroyInstance,destroyInstance);
    INTERCEPT(xrCreateSession,createSession);
    INTERCEPT(xrDestroySession,destroySession);
    INTERCEPT(xrCreateSwapchain,createChain);
    INTERCEPT(xrDestroySwapchain,destroyChain);
    INTERCEPT(xrAcquireSwapchainImage,acquire);
    INTERCEPT(xrWaitSwapchainImage,waitImage);
    INTERCEPT(xrReleaseSwapchainImage,release);
    INTERCEPT(xrEndFrame,endFrame);
#undef INTERCEPT
    return r;
}
XrResult XRAPI_CALL createInstance(const XrInstanceCreateInfo* info,const XrApiLayerCreateInfo* layer,XrInstance* out) {
    if (!layer || !layer->nextInfo || !out || !info) return XR_ERROR_INITIALIZATION_FAILED;
    auto link=layer->nextInfo;
    auto copy=*layer;
    copy.nextInfo=link->next;
    auto r=link->nextCreateApiLayerInstance(info,&copy,out);
    if (XR_FAILED(r) || primary) return r;
    next.gipa=link->nextGetInstanceProcAddr;
#define LOAD(field,fn) if (XR_FAILED(next.gipa(*out,#fn,reinterpret_cast<PFN_xrVoidFunction*>(&next.field))) || !next.field) return r
    LOAD(destroy,xrDestroyInstance);
    LOAD(createSession,xrCreateSession);
    LOAD(destroySession,xrDestroySession);
    LOAD(createChain,xrCreateSwapchain);
    LOAD(destroyChain,xrDestroySwapchain);
    LOAD(enumerate,xrEnumerateSwapchainImages);
    LOAD(acquire,xrAcquireSwapchainImage);
    LOAD(wait,xrWaitSwapchainImage);
    LOAD(release,xrReleaseSwapchainImage);
    LOAD(end,xrEndFrame);
#undef LOAD
    primary=*out;
    return r;
}
}
extern "C" __declspec(dllexport) XrResult XRAPI_CALL xrNegotiateLoaderApiLayerInterface(
    const XrNegotiateLoaderInfo* loader,const char* name,XrNegotiateApiLayerRequest* req) {
    if (!loader || !name || !req || strcmp(name,LayerName) ||
        loader->structType!=XR_LOADER_INTERFACE_STRUCT_LOADER_INFO ||
        req->structType!=XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST ||
        loader->structSize<sizeof(*loader) || req->structSize<sizeof(*req) ||
        loader->minInterfaceVersion>1 || loader->maxInterfaceVersion<1 ||
        loader->maxApiVersion<XR_MAKE_VERSION(1,0,0) || loader->minApiVersion>XR_CURRENT_API_VERSION)
        return XR_ERROR_INITIALIZATION_FAILED;
    req->layerInterfaceVersion=1;
    req->layerApiVersion=std::min(loader->maxApiVersion,XR_CURRENT_API_VERSION);
    req->getInstanceProcAddr=getProc;
    req->createApiLayerInstance=createInstance;
    return XR_SUCCESS;
}

