// Test-only downstream runtime. No HMD or system OpenXR configuration required.
#include "Bridge.h"
#include <iostream>
#include <string>
#define CHECK(x) do { if (!(x)) { std::cerr << "failed line " << __LINE__ << std::endl; exit(1); } } while(0)
static ComPtr<ID3D11Device> device;
static ComPtr<ID3D11Texture2D> images[2];
static XrResult create(const XrInstanceCreateInfo*,const XrApiLayerCreateInfo*,XrInstance* i) { *i=(XrInstance)1; return XR_SUCCESS; }
static XrResult session(XrInstance,const XrSessionCreateInfo*,XrSession* s) { *s=(XrSession)2; return XR_SUCCESS; }
static XrResult chain(XrSession,const XrSwapchainCreateInfo* ci,XrSwapchain* out) {
    bool depth=ci->format==DXGI_FORMAT_D32_FLOAT;
    auto& tex=images[depth];
    *out=reinterpret_cast<XrSwapchain>(std::addressof(tex));
    D3D11_TEXTURE2D_DESC d{256,128,1,2,DXGI_FORMAT(ci->format),{1,0},D3D11_USAGE_DEFAULT,
        UINT(depth?D3D11_BIND_DEPTH_STENCIL:D3D11_BIND_RENDER_TARGET)};
    uint32_t a[256*128],b[256*128];
    for (auto& v:a) v=depth?0x3f000000:0xff0000ff;
    for (auto& v:b) v=depth?0x3f000000:0xff00ff00;
    D3D11_SUBRESOURCE_DATA data[]={{a,1024},{b,1024}};
    CHECK(SUCCEEDED(device->CreateTexture2D(&d,data,&tex)));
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
static XrResult end(XrSession,const XrFrameEndInfo*) { return XR_SUCCESS; }
static XrResult destroy(XrInstance) { return XR_SUCCESS; }
static XrResult destroySession(XrSession) { return XR_SUCCESS; }
static XrResult destroyChain(XrSwapchain) { return XR_SUCCESS; }
static XrResult properties(XrInstance,XrInstanceProperties* p) {
    strcpy_s(p->runtimeName,"Synthetic XR"); return XR_SUCCESS;
}
static XrResult proc(XrInstance,const char* name,PFN_xrVoidFunction* f) {
#define ENTRY(fn,impl) if(!strcmp(name,#fn)){ PFN_##fn p=impl; *f=(PFN_xrVoidFunction)p; return XR_SUCCESS; }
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
    for (int i=0;i<2;i++){
        XrSwapchainCreateInfo c{XR_TYPE_SWAPCHAIN_CREATE_INFO};
        c.usageFlags=i?XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT:XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
        c.format=i?DXGI_FORMAT_D32_FLOAT:DXGI_FORMAT_R8G8B8A8_UNORM;
        c.width=256;c.height=128;c.arraySize=2;c.faceCount=c.sampleCount=c.mipCount=1;
        CHECK(xrCreateSwapchain(s,&c,&chains[i])==XR_SUCCESS);
    }
    std::string cmd;
    while(std::getline(std::cin,cmd)){
        for(auto h:chains){
            uint32_t index;
            CHECK(xrAcquireSwapchainImage(h,nullptr,&index)==XR_SUCCESS);
            XrSwapchainImageWaitInfo wi{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
            CHECK(xrWaitSwapchainImage(h,&wi)==XR_SUCCESS);
            CHECK(xrReleaseSwapchainImage(h,nullptr)==XR_SUCCESS);
        }
        XrCompositionLayerProjectionView eyes[2]{};
        XrCompositionLayerDepthInfoKHR z[2]{};
        for(uint32_t i=0;i<2;i++){
            XrRect2Di rect{{4,4},{240,120}};
            z[i]={XR_TYPE_COMPOSITION_LAYER_DEPTH_INFO_KHR,nullptr,{chains[1],rect,i},0,1,10,1};
            eyes[i]={XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW,(cmd=="depth" || (cmd=="partial" && i==0))?&z[i]:nullptr,
                {{0,0,0,1},{i?.032f:-.032f,0,0}},{-.8f,.8f,.8f,-.8f},{chains[0],rect,i}};
        }
        XrCompositionLayerProjection projection{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
        projection.viewCount=2;projection.views=eyes;
        auto base=(const XrCompositionLayerBaseHeader*)&projection;
        XrFrameEndInfo frame{XR_TYPE_FRAME_END_INFO,nullptr,1000000000,XR_ENVIRONMENT_BLEND_MODE_OPAQUE,1,&base};
        CHECK(xrEndFrame(s,&frame)==XR_SUCCESS);
        std::cout<<"ok"<<std::endl;
    }
    for(auto h:chains) xrDestroySwapchain(h);
    xrDestroySession(s);xrDestroyInstance(instance);
}
