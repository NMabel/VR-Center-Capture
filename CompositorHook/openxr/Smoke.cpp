// Test-only downstream runtime. No HMD or system OpenXR configuration required.
#include "Bridge.h"
#include <iostream>
#include <string>
#include <vector>
#include <limits>
#define CHECK(x) do { if (!(x)) { std::cerr << "failed line " << __LINE__ << std::endl; exit(1); } } while(0)
static ComPtr<ID3D11Device> device;
static ComPtr<ID3D11Texture2D> images[2];
static XrResult create(const XrInstanceCreateInfo*,const XrApiLayerCreateInfo*,XrInstance* i) { *i=(XrInstance)1; return XR_SUCCESS; }
static XrResult session(XrInstance,const XrSessionCreateInfo*,XrSession* s) { *s=(XrSession)2; return XR_SUCCESS; }
static XrResult chain(XrSession,const XrSwapchainCreateInfo* ci,XrSwapchain* out) {
    bool depth=ci->format!=DXGI_FORMAT_R8G8B8A8_UNORM && ci->format!=DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
    auto& tex=images[depth];
    tex.Reset();
    *out=reinterpret_cast<XrSwapchain>(std::addressof(tex));
    D3D11_TEXTURE2D_DESC d{ci->width,ci->height,1,ci->arraySize,DXGI_FORMAT(ci->format),{ci->sampleCount,0},D3D11_USAGE_DEFAULT,
        UINT(depth?D3D11_BIND_DEPTH_STENCIL:D3D11_BIND_RENDER_TARGET)};
    CHECK(SUCCEEDED(device->CreateTexture2D(&d,nullptr,&tex)));
    ComPtr<ID3D11DeviceContext> ctx;
    device->GetImmediateContext(&ctx);
    if(depth) {
        ComPtr<ID3D11DepthStencilView> view;
        CHECK(SUCCEEDED(device->CreateDepthStencilView(tex.Get(),nullptr,&view)));
        ctx->ClearDepthStencilView(view.Get(),D3D11_CLEAR_DEPTH,0.5f,0);
    } else {
        std::vector<uint32_t> data(d.Width*d.Height);
        for(UINT i=0;i<d.ArraySize;i++){
            for(UINT p=0;p<data.size();p++)
                data[p]=d.ArraySize==1 ? (p%d.Width<d.Width/2 ? 0xffff0000 : 0xff00ff00) :
                    (i==0 ? 0xff0000ff : 0xff00ff00);
            ctx->UpdateSubresource(tex.Get(),i,nullptr,data.data(),4*d.Width,0);
        }
    }
    return XR_SUCCESS;
}
static XrResult enumerate(XrSwapchain h,uint32_t n,uint32_t* count,XrSwapchainImageBaseHeader* out) {
    *count=1;
    if(n) reinterpret_cast<XrSwapchainImageD3D11KHR*>(out)->texture=reinterpret_cast<ComPtr<ID3D11Texture2D>*>(h)->Get();
    return XR_SUCCESS;
}
static XrResult acquire(XrSwapchain,const XrSwapchainImageAcquireInfo*,uint32_t* i) { *i=0; return XR_SUCCESS; }
static XrResult waitFor(XrSwapchain,const XrSwapchainImageWaitInfo*) { return XR_SUCCESS; }
static XrResult release(XrSwapchain,const XrSwapchainImageReleaseInfo*) { return XR_SUCCESS; }
static XrResult end(XrSession,const XrFrameEndInfo*) { ComPtr<ID3D11DeviceContext> ctx; device->GetImmediateContext(&ctx); ctx->Flush(); return XR_SUCCESS; }
static XrResult destroy(XrInstance) { return XR_SUCCESS; }
static XrResult destroySession(XrSession) { return XR_SUCCESS; }
static XrResult destroyChain(XrSwapchain) { return XR_SUCCESS; }
static XrResult properties(XrInstance,XrInstanceProperties* p) {
    strcpy_s(p->runtimeName,"Synthetic XR"); return XR_SUCCESS;
}
static XrResult visibility(XrSession,XrViewConfigurationType,UINT eye,XrVisibilityMaskTypeKHR kind,XrVisibilityMaskKHR* mask) {
    CHECK(kind==XR_VISIBILITY_MASK_TYPE_LINE_LOOP_KHR);
    // Left eye has a hidden strip. Right eye has no mask available.
    mask->indexCountOutput=mask->vertexCountOutput=eye==0?4:0;
    if(!eye && mask->vertexCapacityInput>=4 && mask->indexCapacityInput>=4) {
        mask->vertices[0]={-2,-2}; mask->vertices[1]={0.45f,-2};
        mask->vertices[2]={0.45f,2}; mask->vertices[3]={-2,2};
        for(UINT i=0;i<4;i++)mask->indices[i]=i;
    }
    return XR_SUCCESS;
}
static XrResult proc(XrInstance,const char* name,PFN_xrVoidFunction* f) {
#define ENTRY(fn,impl) if(!strcmp(name,#fn)){ PFN_##fn p=impl; *f=(PFN_xrVoidFunction)p; return XR_SUCCESS; }
    ENTRY(xrGetVisibilityMaskKHR,visibility)
    ENTRY(xrGetInstanceProperties,properties)
    ENTRY(xrDestroyInstance,destroy)
    ENTRY(xrCreateSession,session)
    ENTRY(xrDestroySession,destroySession)
    ENTRY(xrCreateSwapchain,chain)
    ENTRY(xrDestroySwapchain,destroyChain)
    ENTRY(xrEnumerateSwapchainImages,enumerate)
    ENTRY(xrAcquireSwapchainImage,acquire)
    ENTRY(xrWaitSwapchainImage,waitFor)
    ENTRY(xrReleaseSwapchainImage,release)
    ENTRY(xrEndFrame,end)
    return XR_ERROR_FUNCTION_UNSUPPORTED;
}
int main(){
    auto dll=LoadLibraryW(L"VMTOpenXRLayer.dll");
    auto negotiate=(PFN_xrNegotiateLoaderApiLayerInterface)GetProcAddress(dll,"xrNegotiateLoaderApiLayerInterface");
    XrNegotiateLoaderInfo loader{XR_LOADER_INTERFACE_STRUCT_LOADER_INFO,1,sizeof(loader),1,1,XR_MAKE_VERSION(1,0,0),XR_CURRENT_API_VERSION};
    XrNegotiateApiLayerRequest req{XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST,1,sizeof(req)};
    CHECK(negotiate && negotiate(&loader,LayerName,&req)==XR_SUCCESS);
    XrApiLayerNextInfo link{};
    link.nextGetInstanceProcAddr=proc; link.nextCreateApiLayerInstance=create;
    XrApiLayerCreateInfo lc{}; lc.nextInfo=&link;
    XrInstanceCreateInfo ci{XR_TYPE_INSTANCE_CREATE_INFO};
    const char* ext[]={XR_KHR_COMPOSITION_LAYER_DEPTH_EXTENSION_NAME,XR_KHR_VISIBILITY_MASK_EXTENSION_NAME};
    ci.enabledExtensionCount=2;ci.enabledExtensionNames=ext;
    XrInstance instance{};
    CHECK(req.createApiLayerInstance(&ci,&lc,&instance)==XR_SUCCESS);
#define GET(fn) PFN_##fn fn{}; CHECK(req.getInstanceProcAddr(instance,#fn,(PFN_xrVoidFunction*)&fn)==XR_SUCCESS)
    GET(xrCreateSession); GET(xrCreateSwapchain); GET(xrAcquireSwapchainImage);
    GET(xrWaitSwapchainImage); GET(xrReleaseSwapchainImage); GET(xrEndFrame);
    GET(xrDestroyInstance); GET(xrDestroySession); GET(xrDestroySwapchain);
    CHECK(SUCCEEDED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,nullptr)));
    XrGraphicsBindingD3D11KHR binding{XR_TYPE_GRAPHICS_BINDING_D3D11_KHR,nullptr,device.Get()};
    XrSessionCreateInfo sc{XR_TYPE_SESSION_CREATE_INFO,&binding};
    XrSession s{};
    CHECK(xrCreateSession(instance,&sc,&s)==XR_SUCCESS);
    XrSwapchain chains[2]{};
    std::string cmd,previous;
    while(std::getline(std::cin,cmd)){
        bool wide=cmd=="wide" || cmd=="detached" || cmd=="stale";
        bool half=cmd=="d16";
        bool flip=cmd=="flip"; if(flip) cmd=previous;
        if(previous!=cmd && !(cmd=="stale" && previous=="detached")){
            for(auto h:chains) if(h) xrDestroySwapchain(h);
            for (int i=0;i<2;i++){
                XrSwapchainCreateInfo c{XR_TYPE_SWAPCHAIN_CREATE_INFO};
                c.usageFlags=i?XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT:XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
                if(cmd=="detached" && i) c.usageFlags=XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT;
                c.format=i?(wide?DXGI_FORMAT_D32_FLOAT_S8X24_UINT:half?DXGI_FORMAT_D16_UNORM:
                    cmd=="msaa"?DXGI_FORMAT_D24_UNORM_S8_UINT:DXGI_FORMAT_D32_FLOAT):
                    (wide?DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:DXGI_FORMAT_R8G8B8A8_UNORM);
                c.width=wide?1024:(i && half?128:256);
                c.height=wide?512:(i && half?64:128);
                c.arraySize=wide?1:2;c.faceCount=c.mipCount=1;
                c.sampleCount=i && cmd=="msaa"?4:1;
                CHECK(xrCreateSwapchain(s,&c,&chains[i])==XR_SUCCESS);
            }
        }
        previous=cmd;
        for(auto h:chains){
            if(cmd=="stale" && h==chains[1]) continue;
            uint32_t index;
            CHECK(xrAcquireSwapchainImage(h,nullptr,&index)==XR_SUCCESS);
            XrSwapchainImageWaitInfo wi{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
            CHECK(xrWaitSwapchainImage(h,&wi)==XR_SUCCESS);
            CHECK(xrReleaseSwapchainImage(h,nullptr)==XR_SUCCESS);
        }
        XrCompositionLayerProjectionView eyes[2]{};
        XrCompositionLayerDepthInfoKHR z[2]{};
        for(uint32_t i=0;i<2;i++){
            XrRect2Di rect=wide?XrRect2Di{{int(i*512),0},{512,512}}:XrRect2Di{{4,4},{240,120}};
            auto drect=half?XrRect2Di{{2,2},{120,60}}:rect;
            UINT slice=wide?0:i;
            bool attached=cmd!="eyes" && cmd!="detached" && cmd!="stale" && !(cmd=="partial" && i==1);
            z[i]={XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR,nullptr,{chains[1],drect,slice},0,1,10,1};
            if(half) {z[i].nearZ=1;z[i].farZ=10;}
            if(cmd=="wide") {z[i].nearZ=std::numeric_limits<float>::infinity();z[i].farZ=0.1f;}
            if(cmd=="invalid") z[i].nearZ=1;
            eyes[i]={XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW,attached?&z[i]:nullptr,
                {{0,0,0,1},{i?.032f:-.032f,0,0}},{-.8f,.8f,.8f,-.8f},{chains[0],rect,slice}};
        }
        XrCompositionLayerProjection projection{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
        if(flip) std::swap(eyes[0],eyes[1]);
        projection.viewCount=2;projection.views=eyes;
        auto base=(const XrCompositionLayerBaseHeader*)&projection;
        XrFrameEndInfo frame{XR_TYPE_FRAME_END_INFO,nullptr,1000000000,XR_ENVIRONMENT_BLEND_MODE_OPAQUE,1,&base};
        XrCompositionLayerQuad quad{XR_TYPE_COMPOSITION_LAYER_QUAD};
        quad.size={1.2f,0.6f}; quad.pose.orientation.w=1;
        const XrCompositionLayerBaseHeader* layers[]={base,reinterpret_cast<const XrCompositionLayerBaseHeader*>(&quad)};
        frame.layerCount=2;frame.layers=layers;
        CHECK(xrEndFrame(s,&frame)==XR_SUCCESS);
        std::cout<<"ok"<<std::endl;
    }
    for(auto h:chains) xrDestroySwapchain(h);
    xrDestroySession(s);xrDestroyInstance(instance);
}
