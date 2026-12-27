#include "VmtUnrealPublisher.h"
#include <cstdio>
#include <vector>
int main(){
    Microsoft::WRL::ComPtr<ID3D11Device> device;
    if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,
                               D3D11_SDK_VERSION,&device,nullptr,nullptr)))return 2;
    VmtUnrealPublisher publisher;
    if(publisher.Requested())return 3;
    std::vector<unsigned> pixels(640*360);
    for(unsigned y=0;y<360;++y)for(unsigned x=0;x<640;++x)
        pixels[y*640+x]=0xff000000u|((x*255/639)<<16)|((y*255/359)<<8)|0x43;
    D3D11_TEXTURE2D_DESC d{640,360,1,1,DXGI_FORMAT_B8G8R8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE,0,0};
    D3D11_SUBRESOURCE_DATA data{pixels.data(),640*4,0};
    Microsoft::WRL::ComPtr<ID3D11Texture2D> src;
    if(FAILED(device->CreateTexture2D(&d,&data,&src)))return 4;
    for(int i=0;i<150;++i){
        if(publisher.Publish(src.Get())){
            puts("Published one shared texture");Sleep(8000);return 0;
        }
        Sleep(100);
    }
    return 5;
}
