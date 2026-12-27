#include "Bridge.h"
#include "Pack.h"
#include <algorithm>
#include <dxgi1_4.h>
#include <chrono>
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

// Mirrored by OpenXrSource.Stage. CopyResource is asynchronous and returns no HRESULT.
enum Stage : UINT { None, Created, Acquired, Waited, Snapshot, Texture, View, Copied,
    Released, Missing, Rectangle, Usage, Enumerate, AcquireError, WaitError, ReleaseError,
    Unsupported, Protected, Packing, Published, Ambiguous, NotReleased };
bool depthExtension{};
PFN_xrGetVisibilityMaskKHR getVisibility{};
PFN_xrPollEvent pollNext{};

// Rasterize the runtime line loop once in tangent space. Changing projection
// FOV only changes the affine lookup, never the cached texture.
struct Visibility {
    bool queried{};
    ComPtr<ID3D11ShaderResourceView> view;
    float left{},bottom{},width{},height{};
    void init(XrSession session,UINT eye,ID3D11Device* device) noexcept {
        if(queried || !getVisibility) return;
        queried=true;
        try {
            XrVisibilityMaskKHR m{XR_TYPE_VISIBILITY_MASK_KHR};
            auto fetch=[&]() {return getVisibility(session,XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO,
                eye,XR_VISIBILITY_MASK_TYPE_LINE_LOOP_KHR,&m);};
            if(fetch()!=XR_SUCCESS || m.vertexCountOutput<3 || m.vertexCountOutput>2048 ||
               m.indexCountOutput!=m.vertexCountOutput) return;
            std::vector<XrVector2f> vertices(m.vertexCountOutput);
            std::vector<UINT> indices(m.indexCountOutput);
            m.vertices=vertices.data(); m.indices=indices.data();
            m.vertexCapacityInput=m.vertexCountOutput; m.indexCapacityInput=m.indexCountOutput;
            if(fetch()!=XR_SUCCESS || m.vertexCountOutput!=vertices.size() || m.indexCountOutput!=indices.size()) return;
            float right=left=vertices[0].x,top=bottom=vertices[0].y;
            for(auto i:indices) {
                if(i>=vertices.size())return;
                auto v=vertices[i];
                if(!std::isfinite(v.x)||!std::isfinite(v.y))return;
                left=std::min(left,v.x);right=std::max(right,v.x);
                bottom=std::min(bottom,v.y);top=std::max(top,v.y);
            }
            width=right-left; height=top-bottom;
            if(!(width>0 && height>0 && width<100 && height<100))return;
            constexpr UINT N=256;
            std::vector<unsigned char> pixels(N*N);
            std::vector<float> cuts;
            for(UINT row=0;row<N;row++) {
                float y=bottom+(row+0.5f)*height/N;
                cuts.clear();
                auto a=vertices[indices.back()];
                for(auto i:indices) {
                    auto b=vertices[i];
                    if((a.y>y)!=(b.y>y)) cuts.push_back(a.x+(b.x-a.x)*((y-a.y)/(b.y-a.y)));
                    a=b;
                }
                if(cuts.size()%2)return;
                std::sort(cuts.begin(),cuts.end());
                for(size_t i=0;i<cuts.size();i+=2) {
                    auto col=[&](float x){return int(std::clamp(std::ceil((x-left)*N/width-0.5f),0.f,float(N)));};
                    std::fill(pixels.begin()+row*N+col(cuts[i]),pixels.begin()+row*N+col(cuts[i+1]),255);
                }
            }
            D3D11_TEXTURE2D_DESC desc{N,N,1,1,DXGI_FORMAT_R8_UNORM,{1,0},D3D11_USAGE_IMMUTABLE,D3D11_BIND_SHADER_RESOURCE};
            D3D11_SUBRESOURCE_DATA data{pixels.data(),N,0};
            ComPtr<ID3D11Texture2D> tex;
            if(SUCCEEDED(device->CreateTexture2D(&desc,&data,&tex)))
                device->CreateShaderResourceView(tex.Get(),nullptr,&view);
        } catch(...) {} // Optional data must never interrupt submission.
    }
};
LONG launchId{};
void signal(Channel* c,LONG state,LONG error=0) {
    if (!c) return;
    c->reserved=launchId;
    c->pid=GetCurrentProcessId(); c->state=state; c->error=error;
    InterlockedExchange(&c->tick,LONG(GetTickCount64()));
}
void startup(LONG state,LONG error=0) {
    Mapping m;
    if (m.open()) signal(m.data,state,error);
}
using Clock=std::chrono::steady_clock;
static LONG elapsedUs(Clock::time_point start) {
    return LONG(std::chrono::duration_cast<std::chrono::microseconds>(Clock::now()-start).count());
}
struct Plan {
    XrSwapchainSubImage color[2]{};
    XrSwapchain depth[2]{};
    XrSpace space{};
    bool attached{};
    static bool same(const XrSwapchainSubImage& a,const XrSwapchainSubImage& b) {
        return a.swapchain==b.swapchain && a.imageArrayIndex==b.imageArrayIndex &&
            !memcmp(&a.imageRect,&b.imageRect,sizeof(a.imageRect));
    }
    bool matches(const Plan& other) const {
        return space==other.space && same(color[0],other.color[0]) && same(color[1],other.color[1]) &&
            depth[0]==other.depth[0] && depth[1]==other.depth[1];
    }
};
struct Chain {
    UINT cropW{},cropH{};
    UINT stage=Created,error{};
    uint64_t releasedFrame{};
    Format fmt;
    uint32_t format{};
    uint32_t w{},h{},slices{},samples{};
    std::vector<XrSwapchainImageD3D11KHR> images; // borrowed, lifetime ends at destroy
    std::deque<uint32_t> acquired;
    bool waited{}, valid{};
    ComPtr<ID3D11Texture2D> copy;
    ComPtr<ID3D11ShaderResourceView> views[2];

    void clear() { cropW=cropH=0; valid=false; copy.Reset(); for (auto& v:views) v.Reset(); }

    bool snapshot(ID3D11Device* device, ID3D11DeviceContext* ctx, uint32_t index,const XrSwapchainSubImage* region) {
        stage=Snapshot; error=0;
        if (index >= images.size()) return false;
        auto src = images[index].texture;
        if (!src) return false;
        D3D11_TEXTURE2D_DESC d{};
        src->GetDesc(&d);
        if (d.Width!=w || d.Height!=h || d.ArraySize!=slices || d.MipLevels!=1 ||
            d.SampleDesc.Count!=samples || (d.MiscFlags & (D3D11_RESOURCE_MISC_RESTRICTED_CONTENT |
            D3D11_RESOURCE_MISC_HW_PROTECTED))) return false;
        bool resolve = samples>1 && !fmt.depth;
        if(samples!=1 || fmt.depth) region=nullptr;
        UINT cw=region ? region->imageRect.extent.width : 0;
        UINT ch=region ? region->imageRect.extent.height : 0;
        if(cropW!=cw || cropH!=ch) clear();
        cropW=cw; cropH=ch;
        if(region) {d.Width=cw; d.Height=ch; d.ArraySize=1;}
        if (!copy) {
            d.Format=fmt.texture;
            d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            d.MiscFlags=d.CPUAccessFlags=0;
            d.Usage=D3D11_USAGE_DEFAULT;
            if (resolve) d.SampleDesc={1,0};
            stage=Texture;
            if (FAILED(error=device->CreateTexture2D(&d,nullptr,&copy))) return false;
            stage=View;
            for (UINT i=0;i<d.ArraySize;++i) {
                D3D11_SHADER_RESOURCE_VIEW_DESC v{};
                v.Format=fmt.view;
                if (d.SampleDesc.Count>1) {
                    v.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DMSARRAY;
                    v.Texture2DMSArray={i,1};
                } else {
                    v.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
                    v.Texture2DArray={0,1,i,1};
                }
                if (FAILED(error=device->CreateShaderResourceView(copy.Get(),&v,&views[i]))) {clear(); return false;}
            }
        }
        if(region) {
            auto& p=region->imageRect.offset;
            D3D11_BOX box{UINT(p.x),UINT(p.y),0,UINT(p.x)+cw,UINT(p.y)+ch,1};
            ctx->CopySubresourceRegion(copy.Get(),0,0,0,0,src,region->imageArrayIndex,&box);
        } else if (resolve) {
            for (UINT i=0;i<slices;++i) ctx->ResolveSubresource(copy.Get(),i,src,i,fmt.view);
        } else ctx->CopyResource(copy.Get(),src);
        stage=Copied;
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
    float maskX,maskY,maskW,maskH;
};
static_assert(sizeof(Constants)==80);
// Optional profiling, sampled once per second. Never poll in a loop or force
// a flush. Keep each timestamp interval within one intercepted call.
struct GpuSample {
    ComPtr<ID3D11Query> period, first, last;
    bool pending{}, disabled{};
    void read(ID3D11DeviceContext* ctx,volatile LONG& value) {
        if(!pending) return;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT freq{};
        UINT64 a{},b{};
        constexpr UINT flags=D3D11_ASYNC_GETDATA_DONOTFLUSH;
        if(ctx->GetData(period.Get(),&freq,sizeof(freq),flags)!=S_OK ||
           ctx->GetData(first.Get(),&a,sizeof(a),flags)!=S_OK ||
           ctx->GetData(last.Get(),&b,sizeof(b),flags)!=S_OK) return;
        pending=false;
        value=!freq.Disjoint && freq.Frequency && b>=a ?
            1+LONG(std::min(1e9,double(b-a)*1e6/freq.Frequency)) : 0;
    }
    bool begin(ID3D11Device* device,ID3D11DeviceContext* ctx) {
        if(disabled || pending) return false;
        if(!period) {
            D3D11_QUERY_DESC span{D3D11_QUERY_TIMESTAMP_DISJOINT,0}, stamp{D3D11_QUERY_TIMESTAMP,0};
            if(FAILED(device->CreateQuery(&span,&period)) ||
               FAILED(device->CreateQuery(&stamp,&first)) ||
               FAILED(device->CreateQuery(&stamp,&last))) {
                disabled=true;
                return false;
            }
        }
        ctx->Begin(period.Get());
        ctx->End(first.Get());
        return true;
    }
    void end(ID3D11DeviceContext* ctx) {
        ctx->End(last.Get());
        ctx->End(period.Get());
        pending=true;
    }
};

struct Session {
    Visibility masks[2];
    GpuSample gpuCopy,gpuPack;
    bool sampleCopy{},samplePack{};
    Clock::time_point nextSample{};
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
    uint64_t frame=1;
    Plan plan{};
    UINT opt{},mode{},selected{},scale{},outW{},outH{};
    LONG ticket{},consumed{},paused{},slow{},copyTime{};
    bool mono{},armed{},attempted{},pending{},atlasMono{};
    Clock::time_point due{},lastEnd{},queued{},lastBudget{};
    ComPtr<ID3D11Query> fence;
    ComPtr<IDXGIAdapter3> memory;
    uint64_t available{}, autoLimitMiB{128};
    void dropTextures() {
        for(auto& pair:chains) pair.second.clear();
        uav.Reset(); key.Reset(); atlas.Reset();
    }
    void stop(LONG reason) {
        paused=reason; armed=false;
        dropTextures();
        signal(mapping.data,reason);
    }
    UINT depthStage{},depthError{};
    void note(UINT stage,UINT error=0) {
        std::lock_guard<std::mutex> l(guard);
        depthStage=stage; depthError=error;
    }
    std::unordered_map<XrSwapchain,Chain> chains;

    bool active() {
        auto now=GetTickCount64();
        if (!mapping.data) {
            if (probe>now) return false;
            probe=now+250;
            if (!mapping.open()) return false;
        }
        auto t=static_cast<DWORD>(mapping.data->requestMs);
        if (!t || DWORD(GetTickCount64())-t>1500) {
            mapping.close();
            dropTextures(); pending=false; fence.Reset(); armed=false; attempted=false; paused=slow=consumed=0;
            plan={}; lastEnd={}; due={};
            return false;
        }
        return true;
    }

    // Use the last submitted layout only to schedule copies. Publication validates
    // every subimage and generation again against this frame's actual submission.
    bool describe(const XrCompositionLayerProjection& layer,Plan& p) {
        p.space=layer.space;
        for(UINT i=0;i<2;i++) {
            auto& eye=layer.views[i];
            auto& a=p.color[i]=eye.subImage;
            auto it=chains.find(a.swapchain);
            if(it==chains.end() || it->second.fmt.depth) return false;
            auto& c=it->second;
            auto& r=a.imageRect;
            if(r.offset.x<0 || r.offset.y<0 || r.extent.width<=0 || r.extent.height<=0 ||
               UINT(r.offset.x)+UINT(r.extent.width)>c.w || UINT(r.offset.y)+UINT(r.extent.height)>c.h ||
               a.imageArrayIndex>=c.slices) return false;
            auto z=find<XrCompositionLayerDepthInfoKHR>(eye.next,XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR);
            if(z) p.depth[i]=z->subImage.swapchain;
        }
        p.attached=p.depth[0] && p.depth[1];
        // The right eye must be on the positive local X side, even with head roll.
        auto& l=layer.views[0].pose; auto& b=layer.views[1].pose.position;
        auto& q=l.orientation;
        float dx=b.x-l.position.x,dy=b.y-l.position.y,dz=b.z-l.position.z;
        float x=dx*(1-2*(q.y*q.y+q.z*q.z))+dy*2*(q.x*q.y+q.w*q.z)+dz*2*(q.x*q.z-q.w*q.y);
        return std::isfinite(x) && x>0 && !Plan::same(p.color[0],p.color[1]);
    }
    bool wanted(XrSwapchain h,const Chain& c) const {
        if(!c.fmt.depth) return h==plan.color[selected].swapchain || (!mono && h==plan.color[1-selected].swapchain);
        if(mono) return false;
        if(plan.depth[0] || plan.depth[1]) return h==plan.depth[0] || h==plan.depth[1];
        return mode!=0;
    }
    void arm() {
        attempted=true;
        auto* channel=mapping.data;
        if(!channel || paused || !plan.color[0].swapchain) return;
        auto now=Clock::now();
        LONG token=channel->ticket;
        if(!token || token==consumed || now<due) return;
        MemoryBarrier();
        opt=UINT(channel->options); mode=UINT(channel->request);
        selected=(opt>>8)&1; scale=std::clamp(opt&255u,25u,100u);
        mono=(opt&512) || (!plan.attached && mode==0 && !(opt&8192));
        if(pending && fence) {
            BOOL done=FALSE;
            HRESULT hr=ctx->GetData(fence.Get(),&done,sizeof(done),D3D11_ASYNC_GETDATA_DONOTFLUSH);
            if(FAILED(hr)) {stop(12);return;}
            if(hr==S_FALSE && (opt&4096)) {
                signal(channel,15); ++channel->skipped;
                if((opt&2048) && elapsedUs(queued)>120000) stop(11);
                return;
            }
            pending=hr==S_FALSE;
        }
        if(!fence) {
            D3D11_QUERY_DESC desc{D3D11_QUERY_EVENT,0};
            if(FAILED(device->CreateQuery(&desc,&fence))) {stop(12);return;}
        }
        auto& rect=plan.color[mono?selected:0].imageRect.extent;
        outW=std::max(1u,UINT(rect.width)*scale/100);
        outH=std::max(1u,UINT(rect.height)*scale/100);
        uint64_t bytes=uint64_t(outW)*outH*(mono?14:32);
        for(auto& [h,c]:chains) {
            if(!wanted(h,c)) { if(c.copy)c.clear(); continue; }
            uint64_t pixels=mono && c.samples==1 ? uint64_t(rect.width)*rect.height : uint64_t(c.w)*c.h*c.slices;
            bytes+=pixels*(c.fmt.depth?c.samples:1)*(c.format==DXGI_FORMAT_D32_FLOAT_S8X24_UINT ||
                     c.format==DXGI_FORMAT_R16G16B16A16_FLOAT ? 8 : 4);
        }
        constexpr uint64_t MB=1ull<<20;
        channel->estimateMiB=LONG((bytes+MB-1)/MB);
        uint64_t limit=UINT(channel->budgetMiB);
        if(!limit && (opt&1024)) limit=autoLimitMiB;
        if(limit && bytes>limit*MB) {stop(10);return;}
        if(memory && (!atlas || now-lastBudget>std::chrono::milliseconds(500))) {
            DXGI_QUERY_VIDEO_MEMORY_INFO info{};
            if(SUCCEEDED(memory->QueryVideoMemoryInfo(0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&info)) && info.Budget){
                available=info.Budget-std::min(info.CurrentUsage,info.Budget);
                channel->availableMiB=LONG(available/MB);
                if((opt&1024) && available<info.Budget/20+(!atlas || atlasMono!=mono || meta.width!=outW || meta.height!=outH ? bytes:0)) {
                    stop(10);return;
                }
            }
            lastBudget=now;
        }
        if(token!=channel->ticket) return;
        sampleCopy=samplePack=false;
        if(opt&16384) {
            gpuCopy.read(ctx.Get(),channel->gpuFirstCopyUs);
            gpuPack.read(ctx.Get(),channel->gpuPackUs);
            if(now>=nextSample) {
                sampleCopy=samplePack=true;
                nextSample=now+std::chrono::seconds(1);
            }
        }
        ticket=token;
        armed=true; copyTime=0;
        due=now+std::chrono::microseconds(1000000/std::clamp(int(channel->cap),1,120));
    }
    bool prepare(UINT w,UINT h) {
        meta.error=0;
        if (key && atlasMono==mono && meta.width==w && meta.height==h) return true;
        if (!pack && FAILED(meta.error=device->CreateComputeShader(g_pack,sizeof(g_pack),nullptr,&pack))) return false;
        if (!deferred && FAILED(meta.error=device->CreateDeferredContext(0,&deferred))) return false;
        D3D11_BUFFER_DESC b{};
        b.ByteWidth=sizeof(Constants); b.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        if (!constants && FAILED(meta.error=device->CreateBuffer(&b,nullptr,&constants))) return false;
        D3D11_TEXTURE2D_DESC d{};
        d.Width=mono?w:2*w; d.Height=h; d.ArraySize=d.MipLevels=d.SampleDesc.Count=1;
        d.Format=mono?DXGI_FORMAT_R8G8B8A8_UNORM:DXGI_FORMAT_R16G16B16A16_FLOAT;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS;
        d.MiscFlags=D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<IDXGIResource> resource;
        ComPtr<IDXGIKeyedMutex> mutex;
        ComPtr<ID3D11UnorderedAccessView> result;
        HANDLE shared{};
        if (FAILED(meta.error=device->CreateTexture2D(&d,nullptr,&tex)) ||
            FAILED(meta.error=device->CreateUnorderedAccessView(tex.Get(),nullptr,&result)) ||
            FAILED(meta.error=tex.As(&mutex)) || FAILED(meta.error=tex.As(&resource)) ||
            FAILED(meta.error=resource->GetSharedHandle(&shared))) return false;
        atlasMono=mono; atlas=tex; uav=result; key=mutex;
        meta.width=w; meta.height=h; meta.handle=reinterpret_cast<uintptr_t>(shared);
        meta.generation=++generation;
        return true;
    }

    Chain* lookup(const XrSwapchainSubImage& image,bool depth) {
        auto it=chains.find(image.swapchain);
        if (it==chains.end()) return nullptr;
        auto& c=it->second;
        auto& r=image.imageRect;
        if (!c.valid || c.releasedFrame!=frame || c.fmt.depth!=depth || image.imageArrayIndex>=c.slices ||
            r.offset.x<0 || r.offset.y<0 || r.extent.width<=0 || r.extent.height<=0 ||
            UINT(r.offset.x)+UINT(r.extent.width)>c.w || UINT(r.offset.y)+UINT(r.extent.height)>c.h) return nullptr;
        return &c;
    }
    bool publish(const XrCompositionLayerProjection& layer, const XrFrameEndInfo& submission) {
        if (layer.viewCount!=2 || !layer.views) return false;
        auto started=Clock::now();
        meta.reserved=opt | (mono?65536:0);

        meta.layout=layer.views[0].subImage.swapchain!=layer.views[1].subImage.swapchain ? 1 :
            layer.views[0].subImage.imageArrayIndex!=layer.views[1].subImage.imageArrayIndex ? 2 : 3;
        meta.depthChains=meta.matching=meta.manual=0;
        meta.request=mode;
        meta.stage=depthStage; meta.error=depthError;
        auto base=lookup(layer.views[mono?selected:0].subImage,false);
        if (!base) {
            auto it=chains.find(layer.views[0].subImage.swapchain);
            signal(mapping.data,7,it==chains.end() ? 0 : it->second.error);
            return false;
        }
        Chain* match=nullptr;
        for(auto& entry:chains) {
            auto& c=entry.second;
            if (!c.fmt.depth) continue;
            ++meta.depthChains;
            meta.stage=c.stage; meta.error=c.error;
            if(c.valid && c.releasedFrame==frame && c.w==base->w && c.h==base->h && c.slices==base->slices) {
                match=&c;
                ++meta.matching;
            }
        }
        if(meta.matching!=1 || meta.layout==1) match=nullptr;
        bool detached=true;
        for(UINT i=0;i<2;++i)
            if(find<XrCompositionLayerDepthInfoKHR>(layer.views[i].next,XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR)) detached=false;
        // Only infer a layout for one fresh double-wide pair, never reuse an old depth frame.
        const auto& a=layer.views[0].subImage.imageRect;
        const auto& b=layer.views[1].subImage.imageRect;
        bool manual=detached && match && meta.layout==3 && match->slices==1 &&
            a.offset.x==0 && b.offset.x==a.extent.width && a.extent.width==b.extent.width &&
            a.extent.height==b.extent.height && a.offset.y==b.offset.y &&
            UINT(b.offset.x+b.extent.width)==match->w && meta.request>=2 && meta.request<=1000;
        Constants data[2]{};
        ID3D11ShaderResourceView* inputs[2][4]{};
        for (UINT i=0;i<2;i++) {
            const auto& eye=layer.views[i];
            auto color=mono ? base : lookup(eye.subImage,false);
            if (!color) {signal(mapping.data,7);return false;}
            if(!mono || i==selected) inputs[i][0]=color->views[color->cropW?0:eye.subImage.imageArrayIndex].Get();
            meta.eyes[i]={eye.pose,eye.fov};
            auto& cb=data[i];
            cb.width=outW; cb.height=outH; cb.eye=mono?2:i;
            cb.rect=eye.subImage.imageRect;
            auto& info=meta.info[i];
            info={UINT(cb.rect.extent.width),UINT(cb.rect.extent.height),color->format,color->samples};
            if(color->cropW) cb.rect.offset={0,0};
            auto z=find<XrCompositionLayerDepthInfoKHR>(eye.next,XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR);
            info.attached=z!=nullptr;
            if(z) {
                info.nearZ=z->nearZ; info.farZ=z->farZ;
                info.minDepth=z->minDepth; info.maxDepth=z->maxDepth;
                info.metadata=z->minDepth>=0 && z->minDepth<z->maxDepth && z->maxDepth<=1 &&
                    z->nearZ>0 && z->farZ>0 && z->nearZ!=z->farZ;
            }
            auto sub=z ? z->subImage : eye.subImage;
            auto depth=z ? lookup(sub,true) : (detached ? match : nullptr);
            if(!depth) {
                info.stage=meta.matching>1 ? Ambiguous : Missing;
                if(z) {
                    auto it=chains.find(sub.swapchain);
                    if(it!=chains.end()) {
                        info.stage=it->second.valid ? Rectangle : it->second.stage;
                        info.error=it->second.error;
                    }
                }
                continue;
            }
            info.stage=depth->stage; info.error=depth->error;
            info.depthFormat=depth->format;
            info.depthWidth=sub.imageRect.extent.width; info.depthHeight=sub.imageRect.extent.height;
            if(!info.metadata && !manual && meta.request!=1) continue;
            if((opt&32768) && meta.request!=1) {
                auto& mask=masks[i];
                mask.init(handle,i,device.Get());
                if(mask.view) {
                    auto f=eye.fov;
                    cb.maskX=(std::tan(f.angleLeft)-mask.left)/mask.width;
                    cb.maskY=(std::tan(f.angleUp)-mask.bottom)/mask.height;
                    cb.maskW=(std::tan(f.angleRight)-std::tan(f.angleLeft))/mask.width;
                    cb.maskH=(std::tan(f.angleDown)-std::tan(f.angleUp))/mask.height;
                    inputs[i][3]=mask.view.Get();
                    meta.reserved|=131072u<<i;
                }
            }
            cb.depthRect=sub.imageRect; cb.samples=depth->samples;
            info.depthSamples=depth->samples;
            inputs[i][cb.samples>1?2:1]=depth->views[sub.imageArrayIndex].Get();
            if(meta.request==1) cb.nearInv=-1.f;
            else if(manual) {
                meta.manual=1;
                cb.maxDepth=1; cb.farInv=1000.f/meta.request;
                info.nearZ=INFINITY; info.farZ=meta.request/1000.f; info.maxDepth=1;
            } else {
                cb.minDepth=z->minDepth; cb.maxDepth=z->maxDepth;
                cb.nearInv=1.f/z->nearZ; cb.farInv=1.f/z->farZ;
            }
        }
        UINT diagnostic=meta.error;
        if (!prepare(outW,outH)) {signal(mapping.data,5,meta.error);return false;}
        meta.error=diagnostic;
        meta.depth=data[0].samples && data[1].samples;
        // A deferred list with restoration keeps the game's bindings intact.
        deferred->CSSetShader(pack.Get(),nullptr,0);
        deferred->CSSetConstantBuffers(0,1,constants.GetAddressOf());
        deferred->CSSetUnorderedAccessViews(0,1,uav.GetAddressOf(),nullptr);
        for (UINT i=0;i<2;i++) {
            if(mono && i!=selected) continue;
            deferred->UpdateSubresource(constants.Get(),0,nullptr,&data[i],0,0);
            deferred->CSSetShaderResources(0,4,inputs[i]);
            deferred->Dispatch((outW+7)/8,(outH+7)/8,1);
        }
        ComPtr<ID3D11CommandList> list;
        auto hr=deferred->FinishCommandList(FALSE,&list);
        if (FAILED(hr)) {signal(mapping.data,5,hr);return false;}
        auto* channel=mapping.data;
        if (key->AcquireSync(0,0)!=S_OK) {++channel->skipped;return false;} // never wait for a spectator
        auto seq=channel->sequence;
        if (!(seq&1) && InterlockedCompareExchange(&channel->sequence,seq+1,seq)==seq) {
            bool timing=samplePack && gpuPack.begin(device.Get(),ctx.Get());
            ctx->ExecuteCommandList(list.Get(),TRUE);
            if(timing) gpuPack.end(ctx.Get());
            if(fence && !pending) {
                ctx->End(fence.Get());
                pending=true;
                queued=Clock::now();
            }
            // ReleaseSync transfers ownership. Avoid forcing a game-wide Flush.
            meta.ticks=GetTickCount64(); meta.displayTime=submission.displayTime;
            // Only record metadata, never acquire or copy overlay images.
            auto& report=channel->layers;
            report.count=submission.layerCount;
            report.recorded=std::min(16u,report.count);
            for(UINT i=0;i<report.recorded;i++) {
                auto p=submission.layers[i];
                auto& item=report.items[i];
                item={};
                if(!p) continue;
                item.type=int(p->type); item.flags=UINT(p->layerFlags);
                // Frame-local space IDs avoid persisting runtime handles.
                item.space=i+1;
                for(UINT j=0;j<i;j++) if(submission.layers[j] && submission.layers[j]->space==p->space) {
                    item.space=report.items[j].space; break;
                }
                if(p->type==XR_TYPE_COMPOSITION_LAYER_PROJECTION)
                    item.views=reinterpret_cast<const XrCompositionLayerProjection*>(p)->viewCount;
                if(p->type==XR_TYPE_COMPOSITION_LAYER_QUAD) {
                    auto& q=*reinterpret_cast<const XrCompositionLayerQuad*>(p);
                    item.pose=q.pose; item.width=q.size.width; item.height=q.size.height; item.views=q.eyeVisibility;
                }
                if(p->type==XR_TYPE_COMPOSITION_LAYER_CYLINDER_KHR) {
                    auto& c=*reinterpret_cast<const XrCompositionLayerCylinderKHR*>(p);
                    item.pose=c.pose; item.radius=c.radius; item.width=c.centralAngle; item.height=c.aspectRatio; item.views=c.eyeVisibility;
                }
            }
            channel->frame=meta;
            channel->completed=ticket;
            channel->copyUs=copyTime;
            channel->packUs=elapsedUs(started);
            ++channel->published;
            consumed=ticket;
            signal(channel,6);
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
    if (XR_FAILED(r)) {startup(9,r);return r;}
    if (instance!=primary || session()) return r;
    try {
        startup(2);
        auto binding=find<XrGraphicsBindingD3D11KHR>(info->next,XR_TYPE_GRAPHICS_BINDING_D3D11_KHR);
        if (!binding || !binding->device || binding->device->GetFeatureLevel()<D3D_FEATURE_LEVEL_11_0) return r;
        startup(3);
        auto s=std::make_shared<Session>();
        s->meta.extension=depthExtension;
        PFN_xrGetInstanceProperties properties{};
        XrInstanceProperties props{XR_TYPE_INSTANCE_PROPERTIES};
        if (XR_SUCCEEDED(next.gipa(instance,"xrGetInstanceProperties",reinterpret_cast<PFN_xrVoidFunction*>(&properties))) &&
            properties && XR_SUCCEEDED(properties(instance,&props)))
            memcpy(s->meta.runtime,props.runtimeName,sizeof(props.runtimeName));
        s->handle=*out; s->device=binding->device; s->device->GetImmediateContext(&s->ctx);
        ComPtr<IDXGIDevice> dx; ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        if (FAILED(s->device.As(&dx)) || FAILED(dx->GetAdapter(&adapter)) || FAILED(adapter->GetDesc(&desc))) return r;
        adapter.As(&s->memory);
        if(desc.DedicatedVideoMemory)
            s->autoLimitMiB=std::clamp<uint64_t>(desc.DedicatedVideoMemory/(16ull<<20),64,512);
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
    if (!s || h!=s->handle || !info) return next.createChain(h,info,out);
    if (info->faceCount!=1 || info->mipCount!=1 || info->arraySize>2 ||
        (info->createFlags & XR_SWAPCHAIN_CREATE_PROTECTED_CONTENT_BIT) || info->width>8192 || info->height>8192) {
        if(info->usageFlags & XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT)
            s->note((info->createFlags & XR_SWAPCHAIN_CREATE_PROTECTED_CONTENT_BIT) ? Protected : Unsupported);
        return next.createChain(h,info,out);
    }
    auto fmt=supported(static_cast<DXGI_FORMAT>(info->format));
    // Some runtimes expose transfer-only depth chains. Use the typed format to classify them.
    if (!fmt.texture || (!fmt.depth && !(info->usageFlags & XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT))) {
        if(info->usageFlags & XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT) s->note(Unsupported);
        return next.createChain(h,info,out);
    }
    auto ci=*info;
    ci.usageFlags|=XR_SWAPCHAIN_USAGE_TRANSFER_SRC_BIT;
    auto r=next.createChain(h,&ci,out);
    if (XR_FAILED(r)) {
        if(fmt.depth) s->note(Usage,r);
        return ci.usageFlags!=info->usageFlags ? next.createChain(h,info,out) : r;
    }
    try {
        UINT n=0;
        auto result=next.enumerate(*out,0,&n,nullptr);
        if (XR_FAILED(result) || !n || n>128) {if(fmt.depth)s->note(Enumerate,result);return r;}
        Chain c;
        c.images.resize(n,{XR_TYPE_SWAPCHAIN_IMAGE_D3D11_KHR});
        result=next.enumerate(*out,n,&n,reinterpret_cast<XrSwapchainImageBaseHeader*>(c.images.data()));
        if (XR_FAILED(result)) {if(fmt.depth)s->note(Enumerate,result);return r;}
        c.w=ci.width; c.h=ci.height; c.slices=ci.arraySize; c.samples=ci.sampleCount; c.fmt=fmt; c.format=static_cast<uint32_t>(ci.format);
        std::lock_guard<std::mutex> l(s->guard);
        s->chains.emplace(*out,std::move(c));
    } catch (...) {}
    return r;
}
XrResult XRAPI_CALL destroyChain(XrSwapchain h) {
    if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        s->chains.erase(h); s->plan={}; s->armed=false;
    }
    return next.destroyChain(h);
}
XrResult XRAPI_CALL acquire(XrSwapchain h,const XrSwapchainImageAcquireInfo* info,uint32_t* index) {
    auto r=next.acquire(h,info,index);
    if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            if(XR_FAILED(r)){it->second.stage=AcquireError;it->second.error=r;return r;}
            try { it->second.acquired.push_back(*index); it->second.stage=Acquired; it->second.error=0; }
            catch (...) { s->chains.erase(it); }
        }
    }
    return r;
}
XrResult XRAPI_CALL waitImage(XrSwapchain h,const XrSwapchainImageWaitInfo* info) {
    auto r=next.wait(h,info);
    if (auto s=session()) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            auto& c=it->second;
            if(r==XR_SUCCESS || r==XR_SESSION_LOSS_PENDING) {c.waited=true;c.stage=Waited;}
            else {c.stage=WaitError;c.error=r;}
        }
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
            if(c.waited && !c.acquired.empty() && s->active()) {
                if(!s->attempted)s->arm();
                if(s->armed && s->wanted(h,c)) {
                    auto start=Clock::now();
                    bool timing=s->sampleCopy && s->gpuCopy.begin(s->device.Get(),s->ctx.Get());
                    s->sampleCopy=false;
                    copied=c.snapshot(s->device.Get(),s->ctx.Get(),c.acquired.front(),
                        s->mono ? &s->plan.color[s->selected] : nullptr);
                    if(timing) s->gpuCopy.end(s->ctx.Get());
                    s->copyTime+=elapsedUs(start);
                }
            }
        }
    }
    auto r=next.release(h,info);
    if (s) {
        std::lock_guard<std::mutex> l(s->guard);
        auto it=s->chains.find(h);
        if (it!=s->chains.end()) {
            auto& c=it->second;
            c.valid=copied && XR_SUCCEEDED(r);
            if(c.valid) {c.stage=Released;c.releasedFrame=s->frame;}
            if(XR_FAILED(r)) {c.stage=ReleaseError;c.error=r;}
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
    if (s && h==s->handle && info) {
        std::lock_guard<std::mutex> l(s->guard);
        bool live=s->active();
        auto* channel=s->mapping.data;
        auto now=Clock::now();
        if(live && !s->paused) {
            if(s->lastEnd!=Clock::time_point{}) {
                auto us=elapsedUs(s->lastEnd);
                channel->intervalUs=us;
                if(channel->options&2048) {
                    s->slow=us>65000 ? s->slow+1 : 0;
                    if(s->slow>=3) s->stop(11);
                }
            }
            s->lastEnd=now;
        }
        bool stereo=false;
        for (UINT i=0;live && !s->paused && info->layers && i<info->layerCount;i++) {
            auto p=info->layers[i];
            if (!p || p->type!=XR_TYPE_COMPOSITION_LAYER_PROJECTION) continue;
            auto& layer=*reinterpret_cast<const XrCompositionLayerProjection*>(p);
            if(layer.viewCount!=2 || !layer.views)continue;
            stereo=true;
            Plan plan{};
            if(!s->describe(layer,plan)) {s->plan={};signal(channel,13);++channel->skipped;break;}
            if(!s->plan.matches(plan)) {
                ++channel->skipped;
                signal(channel,14);
            } else if(s->armed && s->ticket==channel->ticket && s->opt==UINT(channel->options) &&
                      s->mode==UINT(channel->request)) {
                s->publish(layer,*info);
            }
            s->plan=plan;
            break;
        }
        if(s->armed && s->fence && !s->pending) {
            s->ctx->End(s->fence.Get()); s->pending=true; s->queued=Clock::now();
        }
        if(live && s->paused) signal(channel,s->paused);
        else if(live && !stereo) {s->plan={};signal(channel,4);}
        s->armed=s->attempted=false;
        ++s->frame;
    }
    return next.end(h,info);
}
XrResult XRAPI_CALL pollMask(XrInstance h,XrEventDataBuffer* event) {
    auto result=pollNext(h,event);
    if(result==XR_SUCCESS && event && event->type==XR_TYPE_EVENT_DATA_VISIBILITY_MASK_CHANGED_KHR) {
        auto& change=*reinterpret_cast<XrEventDataVisibilityMaskChangedKHR*>(event);
        auto s=session();
        if(s && change.session==s->handle && change.viewIndex<2) {
            std::lock_guard<std::mutex> lock(s->guard);
            s->masks[change.viewIndex]=Visibility{};
        }
    }
    return result;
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
    if(pollNext && getVisibility) { INTERCEPT(xrPollEvent,pollMask); }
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
    if (XR_FAILED(r)) {startup(8,r);return r;}
    if(primary) return r;
    wchar_t tag[16]{};
    auto count=GetEnvironmentVariableW(L"VMT_XR_LAUNCH",tag,16);
    launchId=count && count<16 ? _wtol(tag) : 0;
    startup(1);
    depthExtension=false;
    for(UINT i=0;i<info->enabledExtensionCount;i++)
        if(!strcmp(info->enabledExtensionNames[i],XR_KHR_COMPOSITION_LAYER_DEPTH_EXTENSION_NAME)) depthExtension=true;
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
    getVisibility=nullptr; pollNext=nullptr;
    for(UINT i=0;i<info->enabledExtensionCount;i++)
        if(!strcmp(info->enabledExtensionNames[i],XR_KHR_VISIBILITY_MASK_EXTENSION_NAME)) {
            next.gipa(*out,"xrGetVisibilityMaskKHR",reinterpret_cast<PFN_xrVoidFunction*>(&getVisibility));
            next.gipa(*out,"xrPollEvent",reinterpret_cast<PFN_xrVoidFunction*>(&pollNext));
        }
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

